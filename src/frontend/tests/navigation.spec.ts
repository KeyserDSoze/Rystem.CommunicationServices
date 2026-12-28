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
 for(const name of ["Overview","Organizations","Membership","Services","Domains","DNS connections","Platform DNS zones","Senders","Sender groups","API keys","Templates","Attachments","Suppressions","Receiving domains","Mailboxes","Aliases","Mailbox users","Receiving settings","Audit","Account"])
   await expect(page.getByRole("button",{name:name+" section",exact:true})).toBeVisible();
 for(const [section,load] of [["Domains","Refresh domains"],["Senders","Refresh senders"],["Sender groups","Refresh sender groups"],["API keys","Refresh API keys"],["Templates","Refresh templates"],["Membership","Refresh administrators"]]){
   await page.getByRole("button",{name:section+" section",exact:true}).click();
   await expect(page.getByRole("button",{name:load,exact:true})).toBeEnabled();
 }
 await expect(page.getByText("No administrators.",{exact:true})).toBeVisible();
 // Every request is for the session's own organization; none names another one.
 expect([...new Set(paths)].sort()).toEqual(["/api/admin/email/api-keys","/api/admin/email/domains","/api/admin/email/readiness","/api/admin/email/sender-groups",
   "/api/admin/email/senders","/api/admin/email/sending","/api/admin/email/templates","/api/admin/organizations/current","/api/admin/organizations/current/administrators","/api/admin/organizations/current/services"]);
});
test("every section name can be read whole, also in Italian",async({page})=>{
 await page.route("**/api/admin/**",route=>route.fulfill({json:new URL(route.request().url()).pathname.endsWith("/auth/me")?{...identity,isPlatformAdministrator:true}:[]}));
 await page.goto("/");
 await page.getByRole("button",{name:"Italiano"}).click();
 const name=page.getByRole("navigation").getByText("Zone DNS di piattaforma",{exact:true});
 await name.click();
 expect(await name.evaluate(x=>({clipped:x.scrollWidth>x.clientWidth+1,wrap:getComputedStyle(x).whiteSpace!=="nowrap"}))).toEqual({clipped:false,wrap:true});
});
