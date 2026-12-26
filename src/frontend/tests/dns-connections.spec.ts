import {test,expect,type Page} from "@playwright/test";

const tenantId="22222222-2222-4222-8222-222222222222",connectionId="66666666-6666-4666-8666-666666666666";
const session={id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false};
const resource="/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg/providers/Microsoft.Network/dnsZones/acme.org";
const directory="77777777-7777-4777-8777-777777777777",application="88888888-8888-4888-8888-888888888888",secret="synthetic~client-secret";

type Connection=Record<string,unknown>;
const connection=(overrides:Connection={}):Connection=>({id:connectionId,provider:"azure_dns",credential:"service_principal",
  zoneResourceId:resource,zoneName:"acme.org",recordTypes:["TXT","MX"],directoryId:directory,applicationId:application,
  status:"active",lastCheck:"success",checkedAt:"2026-12-24T10:00:00Z",createdAt:"2026-12-24T09:00:00Z",revokedAt:null,...overrides});

interface State {enabled:boolean;managedIdentity:boolean;servicePrincipal:boolean;simulated:boolean;connections:Connection[];
  refusal:{status:number;code:string}|null;calls:{method:string;path:string;body:unknown}[]}

async function mock(page:Page,overrides:Partial<State>={}){
  const state:State={enabled:true,managedIdentity:true,servicePrincipal:true,simulated:false,connections:[],refusal:null,calls:[],...overrides};
  await page.route("**/api/admin/**",route=>{
    const request=route.request(),path=new URL(request.url()).pathname,method=request.method();
    if(path.endsWith("/auth/me"))return route.fulfill({json:session});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    if(!path.startsWith("/api/admin/email/dns/connections"))return route.fulfill({json:[]});
    const body=method==="POST"?request.postDataJSON():null;
    state.calls.push({method,path,body});
    if(method==="GET")return route.fulfill({json:{azureDns:{enabled:state.enabled,managedIdentity:state.managedIdentity,
      servicePrincipal:state.servicePrincipal},
      providers:{cloudflare:false,route53:false,googleCloudDns:false},simulated:state.simulated,consentVersion:"dns-consent-v2",connections:state.connections}});
    if(state.refusal)return route.fulfill({status:state.refusal.status,json:{code:state.refusal.code}});
    if(path.endsWith("/revoke")){state.connections=[connection({status:"revoked",revokedAt:"2026-12-24T11:00:00Z"})];return route.fulfill({status:204});}
    if(path.endsWith("/check"))state.connections=[connection({status:"check_failed",lastCheck:"unauthorized"})];
    if(path.endsWith("/check")||path.endsWith("/credential")){
      if(path.endsWith("/credential"))state.connections=[connection()];
      return route.fulfill({json:state.connections[0]});
    }
    state.connections=[connection()];
    return route.fulfill({status:201,json:connection()});
  });
  await page.goto("/");
  await page.getByRole("button",{name:"DNS connections section",exact:true}).click();
  return state;
}
const posts=(state:State)=>state.calls.filter(x=>x.method==="POST");

test("a service principal is saved only after consent and the secret is cleared",async({page})=>{
  const state=await mock(page);
  await expect(page.getByText("No DNS connections.",{exact:true})).toBeVisible();
  await expect(page.getByText("DNS Zone Contributor",{exact:false}).first()).toBeVisible();
  await page.getByRole("button",{name:"Application with a secret",exact:true}).click();
  await page.getByLabel("Zone resource ID",{exact:true}).fill(resource);
  await page.getByLabel("Directory (tenant) ID",{exact:true}).fill(directory);
  await page.getByLabel("Application (client) ID",{exact:true}).fill(application);
  await page.getByLabel("Client secret",{exact:true}).fill(secret);
  const save=page.getByRole("button",{name:"Connect zone",exact:true});
  await expect(save).toBeDisabled();
  await page.getByRole("button",{name:/I allow the platform to create and change TXT and MX records/}).click();
  await save.click();
  await expect(page.getByTestId("dns-connection")).toContainText("acme.org");
  await expect(page.getByTestId("dns-connection")).toContainText("Working");
  expect(posts(state)[0].body).toEqual({provider:"azure_dns",credential:"service_principal",zoneResourceId:resource,recordTypes:["TXT","MX"],
    consentVersion:"dns-consent-v2",accepted:true,directoryId:directory,applicationId:application,clientSecret:secret});
  await expect(page.getByLabel("Client secret",{exact:true})).toHaveCount(0);
  expect(await page.content()).not.toContain(secret);
});

test("a managed identity sends no secret and an unassigned zone is explained",async({page})=>{
  const state=await mock(page,{refusal:{status:403,code:"dns_zone_not_assigned"}});
  await page.getByRole("button",{name:"Platform identity",exact:true}).click();
  await expect(page.getByLabel("Client secret",{exact:true})).toHaveCount(0);
  await page.getByLabel("Zone resource ID",{exact:true}).fill(resource);
  await page.getByRole("button",{name:"MX records",exact:true}).click();
  await page.getByRole("button",{name:/I allow the platform to create and change TXT records/}).click();
  await page.getByRole("button",{name:"Connect zone",exact:true}).click();
  await expect(page.getByRole("alert")).toContainText("has not assigned this zone to your organization");
  expect(posts(state)[0].body).toEqual({provider:"azure_dns",credential:"managed_identity",zoneResourceId:resource,recordTypes:["TXT"],
    consentVersion:"dns-consent-v2",accepted:true});
});

test("a connection can be checked, given a new secret and revoked after confirmation",async({page})=>{
  const state=await mock(page,{connections:[connection()]});
  const card=page.getByTestId("dns-connection");
  await card.getByRole("button",{name:"Check access: acme.org",exact:true}).click();
  await expect(card).toContainText("Access check failed");
  await expect(card).toContainText("The credential was refused");
  await card.getByRole("button",{name:"Replace secret: acme.org",exact:true}).click();
  await page.getByLabel("New client secret",{exact:true}).fill(secret);
  await page.getByRole("button",{name:"Save secret",exact:true}).click();
  await expect(card).toContainText("Working");
  await expect(page.getByLabel("New client secret",{exact:true})).toHaveCount(0);
  await card.getByRole("button",{name:"Revoke: acme.org",exact:true}).click();
  expect(posts(state).filter(x=>x.path.endsWith("/revoke"))).toHaveLength(0);
  await page.getByRole("button",{name:"Confirm revocation",exact:true}).click();
  await expect(card).toContainText("Revoked");
  await expect(card.getByRole("button")).toHaveCount(0);
  expect(posts(state).map(x=>x.path.split("/").pop())).toEqual(["check","credential","revoke"]);
});

test("an installation without the integration offers no form",async({page})=>{
  await mock(page,{enabled:false,managedIdentity:false,servicePrincipal:false});
  await expect(page.getByText("Connecting a DNS provider is switched off on this server.",{exact:false})).toBeVisible();
  await expect(page.getByLabel("Zone resource ID",{exact:true})).toHaveCount(0);
});

test("a simulated provider is labelled",async({page})=>{
  await mock(page,{simulated:true});
  await expect(page.getByTestId("dns-simulated")).toContainText("Simulated provider");
});

test("the screen is in Italian too",async({page})=>{
  await mock(page);
  await page.getByRole("button",{name:"Italiano"}).click();
  await expect(page.getByRole("button",{name:"Collega la zona",exact:true})).toBeVisible();
});

test("the whole consent can be read before accepting it, also on a narrow screen",async({page})=>{
  await mock(page);
  const consent=page.getByRole("button",{name:/I allow the platform to create and change/}).getByText(/I allow the platform/);
  for(const width of [1280,360]){
    await page.setViewportSize({width,height:800});
    expect(await consent.evaluate(x=>({clipped:x.scrollWidth>x.clientWidth+1,wrap:getComputedStyle(x).whiteSpace!=="nowrap"}))).toEqual({clipped:false,wrap:true});
  }
});

test("service records can be allowed too, and the consent names every type",async({page})=>{
  const state=await mock(page);
  await page.getByRole("button",{name:"Platform identity",exact:true}).click();
  await page.getByLabel("Zone resource ID",{exact:true}).fill(resource);
  await page.getByRole("button",{name:/I allow the platform to create and change TXT and MX records/}).click();
  await page.getByRole("button",{name:"SRV records",exact:true}).click();
  // What was accepted did not name them.
  await expect(page.getByRole("button",{name:"Connect zone",exact:true})).toBeDisabled();
  await page.getByRole("button",{name:/I allow the platform to create and change TXT, MX, and SRV records/}).click();
  await page.getByRole("button",{name:"Connect zone",exact:true}).click();
  await expect.poll(()=>posts(state).length).toBe(1);
  expect(posts(state)[0].body).toMatchObject({recordTypes:["TXT","MX","SRV"],consentVersion:"dns-consent-v2"});
});

test("a connection that may write service records is listed with them",async({page})=>{
  await mock(page,{connections:[connection({recordTypes:["TXT","MX","SRV"]})]});
  await expect(page.getByTestId("dns-connection")).toContainText("TXT, MX, SRV");
});
