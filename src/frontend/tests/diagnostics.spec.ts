import {test,expect} from "@playwright/test";
const id="33333333-3333-4333-8333-333333333333",tenantId="22222222-2222-4222-8222-222222222222";
test("publication diagnostics are explicit and fail closed on wrong domain",async({page})=>{
 let calls=0;
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:{id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(path.endsWith("/domains"))return route.fulfill({json:[{id,name:"example.test",txtName:"_rystem-verification.example.test",txtValue:"proof",verified:true,verifiedUntil:null,claimed:true,enabled:true}]});
   if(path.endsWith("/"+id+"/diagnostics")){calls++;expect(req.method()).toBe("POST");expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");expect(req.postDataJSON()).toEqual({});
     return route.fulfill({json:{domainId:calls===1?id:tenantId,scope:"exact-owner-publication-only",spf:{status:"present"},dmarc:{status:"present",policy:"reject",dkimAlignment:"s",spfAlignment:"r",testMode:"n"}}});}
   if(path.endsWith("/dkim"))return route.fulfill({json:[]});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Domains section",exact:true}).click();
 await page.getByRole("button",{name:"Advanced: example.test",exact:true}).click();
 await expect(page.getByRole("button",{name:"Check SPF and DMARC publication",exact:true})).toBeVisible();expect(calls).toBe(0);
 await page.getByRole("button",{name:"Check SPF and DMARC publication",exact:true}).click();
 await expect(page.getByText("Published policy: reject",{exact:true})).toBeVisible();
 await expect(page.getByText("Exact DNS owner publication only — not authentication, effective policy or send authorization.",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Check SPF and DMARC publication",exact:true}).click();
 await expect(page.getByText("Service unavailable. Try again.",{exact:true})).toBeVisible();
 await expect(page.getByText("Published policy: reject",{exact:true})).toHaveCount(0);
});
