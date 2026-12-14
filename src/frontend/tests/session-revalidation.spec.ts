import {test,expect} from "@playwright/test";
const identity={id:"11111111-1111-4111-8111-111111111111",tenantId:"22222222-2222-4222-8222-222222222222",username:"tenant",mustChangePassword:false,isPlatformAdministrator:false};
test("manual refresh discards a dashboard on revoked session",async({page})=>{
 let revoked=false;
 await page.route("**/api/admin/**",route=>revoked?route.fulfill({status:401}):route.fulfill({json:identity}));
 await page.goto("/");
 await page.getByRole("button",{name:"Domains section",exact:true}).click();
 await page.getByLabel("Domain name",{exact:true}).fill("draft.example.test");
 revoked=true;
 await page.getByRole("button",{name:"Refresh session",exact:true}).click();
 await expect(page.getByRole("button",{name:"Sign in",exact:true})).toBeVisible();
 await expect(page.getByLabel("Domain name",{exact:true})).toHaveCount(0);
});
test("failed logout blocks dashboard until explicitly confirmed",async({page})=>{
 let attempts=0;
 await page.route("**/api/admin/auth/**",route=>{
   const path=new URL(route.request().url()).pathname;
   if(path.endsWith("/me"))return route.fulfill({json:identity});
   if(path.endsWith("/csrf"))return route.fulfill({json:{token:"synthetic"}});
   if(path.endsWith("/logout"))return route.fulfill({status:++attempts===1?503:204});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Sign out",exact:true}).click();
 await expect(page.getByRole("button",{name:"Retry server logout",exact:true})).toBeVisible();
 await expect(page.getByRole("button",{name:"Domains section",exact:true})).toHaveCount(0);
 await expect(page.getByRole("button",{name:"Sign in",exact:true})).toHaveCount(0);
 await page.getByRole("button",{name:"Retry server logout",exact:true}).click();
 await expect(page.getByRole("button",{name:"Sign in",exact:true})).toBeVisible();
 expect(attempts).toBe(2);
});
