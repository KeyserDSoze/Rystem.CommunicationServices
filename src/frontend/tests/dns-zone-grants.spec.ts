import {test,expect,type Page} from "@playwright/test";

const tenantId="22222222-2222-4222-8222-222222222222",organizationId="99999999-9999-4999-8999-999999999999",grantId="55555555-5555-4555-8555-555555555555";
const session={id:"11111111-1111-4111-8111-111111111111",tenantId,username:"admin",mustChangePassword:false,isPlatformAdministrator:true};
const resource="/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg/providers/Microsoft.Network/dnsZones/acme.org";
const grant={id:grantId,organizationId,organizationName:"Acme",zoneResourceId:resource,zoneName:"acme.org",createdAt:"2026-12-24T09:00:00Z",revokedAt:null as string|null};

async function mock(page:Page,managedIdentity=true){
  const state={grants:[] as typeof grant[],calls:[] as {path:string;body:unknown}[]};
  await page.route("**/api/admin/**",route=>{
    const request=route.request(),path=new URL(request.url()).pathname,method=request.method();
    if(path.endsWith("/auth/me"))return route.fulfill({json:session});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    if(path==="/api/admin/organizations")return route.fulfill({json:[{id:organizationId,name:"Acme",createdAt:"2026-01-01T00:00:00Z",active:true}]});
    if(!path.startsWith("/api/admin/platform/dns/zone-grants"))return route.fulfill({json:[]});
    if(method==="GET")return route.fulfill({json:{managedIdentity,simulated:false,grants:state.grants}});
    state.calls.push({path,body:request.postDataJSON()});
    if(path.endsWith("/revoke")){state.grants=[{...grant,revokedAt:"2026-12-24T11:00:00Z"}];return route.fulfill({status:204});}
    state.grants=[grant];
    return route.fulfill({status:201,json:grant});
  });
  await page.goto("/");
  await page.getByRole("button",{name:"Platform DNS zones section",exact:true}).click();
  return state;
}

test("the platform administrator assigns a zone to an organization and withdraws it",async({page})=>{
  const state=await mock(page);
  await expect(page.getByText("No zones are assigned.",{exact:true})).toBeVisible();
  const assign=page.getByRole("button",{name:"Assign zone",exact:true});
  await page.getByLabel("Zone resource ID",{exact:true}).fill(resource);
  await expect(assign).toBeDisabled();
  await page.getByRole("button",{name:"Acme",exact:true}).click();
  await assign.click();
  const card=page.getByTestId("dns-zone-grant");
  await expect(card).toContainText("acme.org");
  await expect(card).toContainText("Acme");
  expect(state.calls[0]).toEqual({path:"/api/admin/platform/dns/zone-grants",body:{organizationId,zoneResourceId:resource}});
  await card.getByRole("button",{name:"Withdraw: acme.org",exact:true}).click();
  expect(state.calls).toHaveLength(1);
  await page.getByRole("button",{name:"Confirm withdrawal",exact:true}).click();
  await expect(card).toContainText("Withdrawn");
  expect(state.calls[1].path).toBe("/api/admin/platform/dns/zone-grants/"+grantId+"/revoke");
});

test("without a platform identity no zone can be assigned",async({page})=>{
  await mock(page,false);
  await expect(page.getByText("The platform identity for DNS is not configured on this server.",{exact:false})).toBeVisible();
  await expect(page.getByLabel("Zone resource ID",{exact:true})).toHaveCount(0);
});
