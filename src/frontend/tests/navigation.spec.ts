import {test,expect} from "@playwright/test";
const identity={id:"11111111-1111-4111-8111-111111111111",tenantId:"22222222-2222-4222-8222-222222222222",username:"tenant",mustChangePassword:false,isPlatformAdministrator:false};
test("sections are scoped and discard inactive forms",async({page})=>{
 await page.route("**/api/admin/**",route=>route.fulfill({json:identity}));
 await page.goto("/");
 await expect(page.getByRole("button",{name:"Organizations section",exact:true})).toHaveCount(0);
 await page.getByRole("button",{name:"Domains section",exact:true}).click();
 await page.getByLabel("Domain name",{exact:true}).fill("draft.example.test");
 await page.getByRole("button",{name:"Overview section",exact:true}).click();
 await expect(page.getByLabel("Domain name",{exact:true})).toHaveCount(0);
 await page.getByRole("button",{name:"Domains section",exact:true}).click();
 await expect(page.getByLabel("Domain name",{exact:true})).toHaveValue("");
});
test("the platform administrator has every section for its own organization",async({page})=>{
 const paths:string[]=[];
 await page.route("**/api/admin/**",route=>{
   const path=new URL(route.request().url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:{...identity,isPlatformAdministrator:true}});
   paths.push(path);
   return route.fulfill({json:[]});
 });
 await page.goto("/");
 for(const name of ["Overview","Organizations","Membership","Domains","Senders","Sender groups","API keys","Suppressions","Audit","Account"])
   await expect(page.getByRole("button",{name:name+" section",exact:true})).toBeVisible();
 for(const [section,load] of [["Domains","Load domains"],["Senders","Load senders"],["Sender groups","Load sender groups"],["API keys","Load API keys"],["Membership","Load administrators"]]){
   await page.getByRole("button",{name:section+" section",exact:true}).click();
   await page.getByRole("button",{name:load,exact:true}).click();
 }
 await expect(page.getByText("No administrators.",{exact:true})).toBeVisible();
 // Every request is for the session's own organization; none names another one.
 expect([...new Set(paths)].sort()).toEqual(["/api/admin/email/api-keys","/api/admin/email/domains","/api/admin/email/readiness","/api/admin/email/sender-groups",
   "/api/admin/email/senders","/api/admin/organizations/current/administrators"]);
});
