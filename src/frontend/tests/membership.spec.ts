import {test,expect} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222",id="11111111-1111-4111-8111-111111111111",other="33333333-3333-4333-8333-333333333333";
const password="synthetic-only-temporary-password";
test("tenant settings and membership stay scoped and require confirmation",async({page})=>{
 let name="Original",created=false,enabled=true,writes=0;
 const me={id,tenantId,username:"tenant",enabled:true,mustChangePassword:false,isPlatformAdministrator:false};
 const member=()=>({...me,id:other,username:"second-admin",enabled,mustChangePassword:true});
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:me});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(req.method()==="POST"){
     writes++;expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");
     if(path.endsWith("/current/name")){expect(req.postDataJSON()).toEqual({name:"Renamed"});name="Renamed";return route.fulfill({status:204});}
     if(path.endsWith("/administrators")){expect(req.postDataJSON()).toEqual({username:"second-admin",initialPassword:password});created=true;return route.fulfill({status:201,json:member()});}
     if(path.endsWith("/"+other+"/enabled")){expect(req.postDataJSON()).toEqual({enabled:!enabled});enabled=!enabled;return route.fulfill({status:204});}
   }
   if(path.endsWith("/current"))return route.fulfill({json:{id:tenantId,name,createdAt:"2026-01-01T00:00:00Z"}});
   if(path.endsWith("/administrators"))return route.fulfill({json:[me,...(created?[member()]:[])]});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Membership section",exact:true}).click();
 await expect(page.getByRole("button",{name:"Create organization",exact:true})).toHaveCount(0);
 await page.getByRole("button",{name:"Load current organization",exact:true}).click();
 await page.getByLabel("Organization name",{exact:true}).fill("Renamed");
 await page.getByRole("button",{name:"Rename organization",exact:true}).click();
 await expect(page.getByText("Current name: Renamed",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Load administrators",exact:true}).click();
 await expect(page.getByText("Protected administrator or last enabled member.",{exact:true})).toBeVisible();
 await page.getByLabel("Administrator username",{exact:true}).fill("second-admin");
 await page.getByLabel("Temporary password",{exact:true}).fill(password);
 await page.getByLabel("Confirm temporary password",{exact:true}).fill(password);
 await page.getByRole("button",{name:"Create administrator",exact:true}).click();
 await expect(page.getByText("second-admin",{exact:true})).toBeVisible();
 await expect(page.getByLabel("Temporary password",{exact:true})).toHaveValue("");
 const row=page.getByText("second-admin",{exact:true}).locator("..");
 await row.getByRole("button",{name:"Disable administrator",exact:true}).click();expect(writes).toBe(2);
 await row.getByRole("button",{name:"Confirm administrator disable",exact:true}).click();
 await expect(row.getByRole("button",{name:"Enable administrator",exact:true})).toBeVisible();
 await row.getByRole("button",{name:"Enable administrator",exact:true}).click();
 await row.getByRole("button",{name:"Confirm administrator enable",exact:true}).click();
 await expect(row.getByRole("button",{name:"Disable administrator",exact:true})).toBeVisible();
 expect(writes).toBe(4);
 expect(await page.evaluate(()=>JSON.stringify([localStorage,sessionStorage]))).not.toContain(password);
});
