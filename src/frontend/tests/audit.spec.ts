import {test,expect} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222",id="11111111-1111-4111-8111-111111111111",foreign="33333333-3333-4333-8333-333333333333";
test("audit is bounded and rejects a response from another tenant",async({page})=>{
 let calls=0;
 const entry={id:"44444444-4444-4444-8444-444444444444",tenantId,actorTenantId:foreign,actorAdministratorId:id,targetAdministratorId:null,action:"organization.renamed",occurredAt:"2026-01-01T00:00:00Z"};
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),url=new URL(req.url());
   if(url.pathname.endsWith("/auth/me"))return route.fulfill({json:{id,tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
   if(url.pathname.endsWith("/current/audit")){
     expect(req.method()).toBe("GET");expect(url.searchParams.toString()).toBe("limit="+(calls===0?50:100));
     calls++;return route.fulfill({json:[calls===1?entry:{...entry,tenantId:foreign}]});
   }
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Audit section",exact:true}).click();
 await page.getByRole("button",{name:"Load latest 50 events",exact:true}).click();
 await expect(page.getByText("Organization renamed",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Show event details",exact:true}).click();
 await expect(page.getByText("Actor organization ID: "+foreign,{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Load latest 100 events",exact:true}).click();
 await expect(page.getByText("Service unavailable. Try again.",{exact:true})).toBeVisible();
 await expect(page.getByText("Organization renamed",{exact:true})).toHaveCount(0);
 expect(calls).toBe(2);
});
