import {test,expect,Page} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222",id="11111111-1111-4111-8111-111111111111",other="33333333-3333-4333-8333-333333333333",owner="44444444-4444-4444-8444-444444444444";
const current="synthetic-current-password",next="synthetic-replacement-password",temporary="synthetic-only-temporary-password";
const me={id,tenantId,username:"tenant",enabled:true,mustChangePassword:false,isPlatformAdministrator:false};
const stored=(page:Page)=>page.evaluate(()=>JSON.stringify([localStorage,sessionStorage]));

for(const platform of [false,true]){
 test(`${platform?"the platform":"a tenant"} administrator changes the password from the account page`,async({page})=>{
  let signedIn=true,refuse=true;const writes:unknown[]=[];
  await page.route("**/api/admin/**",async route=>{
    const req=route.request(),path=new URL(req.url()).pathname;
    if(path.endsWith("/auth/me"))return signedIn?route.fulfill({json:{...me,isPlatformAdministrator:platform}}):route.fulfill({status:401});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    if(path.endsWith("/auth/password")){
      expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");writes.push(req.postDataJSON());
      if(refuse){refuse=false;return route.fulfill({status:400,json:{code:"password_rejected"}});}
      signedIn=false;return route.fulfill({status:204});
    }
    return route.fulfill({status:404});
  });
  await page.goto("/");
  await page.getByRole("button",{name:"Account section",exact:true}).click();
  const old=page.getByLabel("Current password",{exact:true}),fresh=page.getByLabel("New password",{exact:true}),
    confirm=page.getByLabel("Confirm new password",{exact:true}),change=page.getByRole("button",{name:"Change password",exact:true});
  const fill=async(a:string,b:string,c:string)=>{await old.fill(a);await fresh.fill(b);await confirm.fill(c);};
  for(const [a,b,c] of [[current,"too-short","too-short"],[current,next,next+"x"],[next,next,next]]){
    await fill(a,b,c);await expect(change).toBeDisabled();
  }
  await fill(current,next,next);await change.click();
  await expect(page.getByText("Password not accepted.",{exact:false})).toBeVisible();
  for(const field of [old,fresh,confirm])await expect(field).toHaveValue("");
  await fill(current,next,next);await change.click();
  await expect(page.getByText("Password changed. Sign in again.")).toBeVisible();
  await expect(page.getByRole("button",{name:"Sign in",exact:true})).toBeVisible();
  await expect(page.getByLabel("Password",{exact:true})).toHaveValue("");
  expect(writes).toEqual([{oldPassword:current,newPassword:next},{oldPassword:current,newPassword:next}]);
  expect(await stored(page)).not.toContain("synthetic-");
 });
}

test("an administrator resets a colleague after confirmation and the fields are cleared",async({page})=>{
 let resets=0,refuse=true;
 const member=(mustChangePassword:boolean)=>({...me,id:other,username:"second-admin",mustChangePassword});
 const platformAdmin={...me,id:owner,username:"admin",isPlatformAdministrator:true};
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:me});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(req.method()==="POST"){
     expect(path).toBe("/api/admin/organizations/current/administrators/"+other+"/reset");
     expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");
     expect(req.postDataJSON()).toEqual({temporaryPassword:temporary,code:"123456"});
     if(refuse){refuse=false;return route.fulfill({status:400,json:{code:"mfa_invalid"}});}
     resets++;return route.fulfill({status:204});
   }
   if(path.endsWith("/administrators"))return route.fulfill({json:[me,member(resets>0),platformAdmin]});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Membership section",exact:true}).click();
 await page.getByRole("button",{name:"Load administrators",exact:true}).click();
 // Neither the signed-in account nor the platform administrator can be reset.
 await expect(page.getByRole("button",{name:"Reset password",exact:true})).toHaveCount(1);
 const row=page.getByText("second-admin",{exact:true}).locator("..");
 const password=page.getByLabel("New temporary password",{exact:true}),confirmation=page.getByLabel("Confirm new temporary password",{exact:true}),
   submit=page.getByRole("button",{name:"Confirm password reset",exact:true}),code=page.getByLabel("Your authenticator or recovery code",{exact:true}),open=row.getByRole("button",{name:"Reset password",exact:true});
 await open.click();
 await expect(page.getByText("This ends the administrator's sessions",{exact:false})).toBeVisible();
 await expect(submit).toBeDisabled();
 await password.fill(temporary);await confirmation.fill(temporary+"x");await expect(submit).toBeDisabled();
 await row.getByRole("button",{name:"Cancel",exact:true}).click();
 await open.click();await expect(password).toHaveValue("");await expect(confirmation).toHaveValue("");
 // The reset is confirmed with the actor's own code.
 await password.fill(temporary);await confirmation.fill(temporary);await expect(submit).toBeDisabled();
 await code.fill("123456");await submit.click();
 await expect(page.getByText("Code not accepted.",{exact:false})).toBeVisible();
 await page.getByRole("button",{name:"Load administrators",exact:true}).click();
 await open.click();await expect(password).toHaveValue("");
 await password.fill(temporary);await confirmation.fill(temporary);
 await expect(code).toHaveValue("");await code.fill("123456");await submit.click();
 await expect(page.getByText("Password reset for: second-admin")).toBeVisible();
 await expect(password).toHaveCount(0);
 await expect(row.getByText("Enabled · First access pending",{exact:true})).toBeVisible();
 expect(resets).toBe(1);
 expect(await stored(page)).not.toContain(temporary);
});

test("reset and recovery have audit labels in both languages",async({page})=>{
 const entry=(n:string,action:string)=>({id:n+n+n+n+n+n+n+n+"-4444-4444-8444-444444444444",tenantId,actorTenantId:tenantId,
   actorAdministratorId:id,targetAdministratorId:other,action,occurredAt:"2026-01-01T00:00:00Z"});
 await page.route("**/api/admin/**",async route=>{
   const path=new URL(route.request().url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:me});
   if(path.endsWith("/current/audit"))return route.fulfill({json:[entry("5","administrator.password_reset"),entry("6","administrator.recovered")]});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Audit section",exact:true}).click();
 await page.getByRole("button",{name:"Load latest 50 events",exact:true}).click();
 await expect(page.getByText("Administrator password reset",{exact:true})).toBeVisible();
 await expect(page.getByText("Administrator recovered offline",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Italiano",exact:true}).click();
 await expect(page.getByText("Password amministratore reimpostata",{exact:true})).toBeVisible();
 await expect(page.getByText("Amministratore recuperato offline",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Sezione account",exact:true}).click();
 await expect(page.getByLabel("Password attuale",{exact:true})).toBeVisible();
});
