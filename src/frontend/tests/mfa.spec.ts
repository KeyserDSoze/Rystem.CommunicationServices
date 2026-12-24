import {test,expect,Page,Route} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222",id="11111111-1111-4111-8111-111111111111";
const password="synthetic-replacement-password";
const secret="GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
const uri="otpauth://totp/Rystem:tenant%4022222222?secret="+secret+"&issuer=Rystem&algorithm=SHA1&digits=6&period=30";
const recovery=Array.from({length:10},(_,i)=>"AAAA-BBBB-CCCC-DDD"+"ABCDEFGHIJ"[i]);
const me={id,tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false,mfaEnrollmentRequired:false,mfaVerified:true};
const restricted={...me,mfaEnrollmentRequired:true,mfaVerified:false};

type Backend={signedIn:boolean;state:typeof me;writes:{path:string;body:unknown}[]};
async function backend(page:Page,state:typeof me,signedIn:boolean,post:(path:string,body:any,route:Route,api:Backend)=>unknown){
 const api:Backend={signedIn,state,writes:[]};
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname.replace("/api/admin/","");
   if(path==="auth/me")return api.signedIn?route.fulfill({json:api.state}):route.fulfill({status:401});
   if(path==="auth/csrf")return route.fulfill({json:{token:"synthetic-csrf"}});
   if(req.method()==="POST"){
     expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");
     api.writes.push({path,body:req.postDataJSON()});
   }
   if(await post(path,req.method()==="POST"?req.postDataJSON():null,route,api)===false)return route.fulfill({status:404});
 });
 return api;
}
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const field=(page:Page,name:string)=>page.getByLabel(name,{exact:true});
const stored=(page:Page)=>page.evaluate(async()=>JSON.stringify([localStorage,sessionStorage,document.cookie,location.href,
  (await indexedDB.databases()).length]));
const visibility=(page:Page,state:"hidden"|"visible")=>page.evaluate(value=>{
  Object.defineProperty(document,"visibilityState",{configurable:true,get:()=>value});
  document.dispatchEvent(new Event("visibilitychange"));
},state);
const clipboard=(page:Page)=>page.addInitScript(()=>{
  Object.defineProperty(navigator,"clipboard",{value:{writeText:async(value:string)=>{(window as any).copied=value;}}});
});
const copied=(page:Page)=>page.evaluate(()=>(window as any).copied as string);

test("sign-in asks for the second factor only after the password",async({page})=>{
 await backend(page,me,false,(path,body,route,api)=>{
   if(path!=="auth/login")return false;
   if(body.password!==password)return route.fulfill({status:401,json:{code:"invalid_credentials"}});
   if(!body.code)return route.fulfill({status:401,json:{code:"mfa_required"}});
   if(body.code!=="123456")return route.fulfill({status:401,json:{code:"mfa_invalid"}});
   api.signedIn=true;return route.fulfill({json:api.state});
 });
 const writes:unknown[]=[];
 page.on("request",request=>{if(request.url().endsWith("/auth/login"))writes.push(request.postDataJSON());});
 await page.goto("/");
 await field(page,"Username").fill("tenant");
 await field(page,"Organization ID (optional)").fill(tenantId);
 await field(page,"Password").fill(password);
 await button(page,"Sign in").click();
 const code=field(page,"Authenticator or recovery code"),verify=button(page,"Verify code");
 await expect(code).toBeVisible();
 await expect(field(page,"Password")).toHaveCount(0);
 await expect(page.getByRole("alert")).toHaveCount(0);
 await expect(verify).toBeDisabled();
 await code.fill("000000");await verify.click();
 await expect(page.getByText("Code not accepted.",{exact:false})).toBeVisible();
 await expect(code).toHaveValue("");
 // Leaving the page forgets the password held for the second step.
 await visibility(page,"hidden");await visibility(page,"visible");
 await expect(field(page,"Password")).toHaveValue("");
 await expect(code).toHaveCount(0);
 await field(page,"Username").fill("tenant");await field(page,"Organization ID (optional)").fill(tenantId);
 await field(page,"Password").fill(password);await button(page,"Sign in").click();
 await button(page,"Cancel").click();
 await expect(field(page,"Password")).toHaveValue("");
 await field(page,"Username").fill("tenant");await field(page,"Organization ID (optional)").fill(tenantId);
 await field(page,"Password").fill(password);await button(page,"Sign in").click();
 await code.fill(" 123456 ");await code.press("Enter");
 await expect(page.getByText("Your session is active.")).toBeVisible();
 const step={username:"tenant",password,tenantId};
 expect(writes).toEqual([step,{...step,code:"000000"},step,step,{...step,code:"123456"}]);
 expect(await stored(page)).not.toContain("synthetic-replacement");
});

test("a first sign-in can only set up the second factor",async({page})=>{
 await clipboard(page);
 let refuse=true;
 const api=await backend(page,restricted,true,(path,body,route,api)=>{
   if(path==="auth/mfa/enrollment")return route.fulfill({json:{secret,uri}});
   if(path==="auth/mfa/confirm"){
     if(refuse){refuse=false;return route.fulfill({status:400,json:{code:"mfa_invalid"}});}
     api.signedIn=false;return route.fulfill({json:{recoveryCodes:recovery}});
   }
   return false;
 });
 await page.goto("/");
 await expect(page.getByText("Set up your second factor",{exact:true})).toBeVisible();
 await expect(page.getByText("Your session is active.")).toHaveCount(0);
 await expect(button(page,"Membership section")).toHaveCount(0);
 await expect(button(page,"Account section")).toHaveCount(0);
 await expect(button(page,"Sign out")).toBeVisible();
 expect(api.writes).toEqual([]);

 await button(page,"Show setup key").click();
 const qr=page.getByRole("img",{name:"QR code for the authenticator app",exact:true});
 await expect(qr).toBeVisible();
 const key=page.getByText("GEZD GNBV GY3T QOJQ GEZD GNBV GY3T QOJQ",{exact:true});
 await expect(key).toBeVisible();
 await button(page,"Copy Setup key").click();
 expect(await copied(page)).toBe(secret);
 // The picture is the provisioning URI, drawn dark on white with a quiet zone in either theme.
 const qrcode=require("qrcode-generator")(0,"M");qrcode.addData(uri);qrcode.make();
 const size=qrcode.getModuleCount() as number;
 await expect(qr).toHaveAttribute("viewBox",`0 0 ${size+8} ${size+8}`);
 const expected:string[]=[];
 for(let row=0;row<size;row++)for(let column=0;column<size;column++)if(qrcode.isDark(row,column))expected.push(`M${column+4} ${row+4}h1v1h-1z`);
 await expect(qr.locator("path")).toHaveAttribute("d",expected.join(""));
 await expect(qr.locator("rect")).toHaveAttribute("fill","#ffffff");

 // Switching to an authenticator on the same device hides the key; the code field still works.
 await visibility(page,"hidden");
 await expect(key).toHaveCount(0);await expect(qr).toHaveCount(0);
 await visibility(page,"visible");
 await expect(button(page,"Show setup key")).toBeVisible();
 await expect(key).toHaveCount(0);
 const code=field(page,"Code from the app"),confirm=button(page,"Confirm code");
 await expect(confirm).toBeDisabled();
 await code.fill("000000");await confirm.click();
 await expect(page.getByText("Code not accepted.",{exact:false})).toBeVisible();
 await expect(code).toHaveValue("");
 await code.fill("123456");await confirm.click();

 await expect(page.getByText("Save your recovery codes",{exact:true})).toBeVisible();
 for(const value of recovery)await expect(page.getByText(value,{exact:true})).toBeVisible();
 await button(page,"Copy all codes").click();
 expect(await copied(page)).toBe(recovery.join("\n"));
 expect(await stored(page)).not.toContain("AAAA-BBBB");
 expect(await stored(page)).not.toContain(secret);
 await button(page,"I saved the codes").click();
 await expect(page.getByText("Second factor ready.",{exact:false})).toBeVisible();
 await expect(button(page,"Sign in")).toBeVisible();
 for(const value of recovery)await expect(page.getByText(value,{exact:true})).toHaveCount(0);
 expect(api.writes.map(x=>x.path)).toEqual(["auth/mfa/enrollment","auth/mfa/confirm","auth/mfa/confirm"]);
 expect(api.writes[2].body).toEqual({code:"123456"});
});

test("recovery codes are gone once the page is hidden, and the steps are in Italian",async({page})=>{
 await backend(page,restricted,true,(path,body,route,api)=>{
   if(path==="auth/mfa/enrollment")return route.fulfill({json:{secret,uri}});
   if(path==="auth/mfa/confirm"){api.signedIn=false;return route.fulfill({json:{recoveryCodes:recovery}});}
   return false;
 });
 await page.goto("/");
 await button(page,"Italiano").click();
 await expect(page.getByText("Configura il secondo fattore",{exact:true})).toBeVisible();
 await button(page,"Mostra chiave di configurazione").click();
 await field(page,"Codice dell’app").fill("123456");await button(page,"Conferma codice").click();
 await expect(page.getByText("Salva i codici di recupero",{exact:true})).toBeVisible();
 await expect(page.getByText(recovery[0],{exact:true})).toBeVisible();
 await visibility(page,"hidden");
 await expect(page.getByText(recovery[0],{exact:true})).toHaveCount(0);
 await visibility(page,"visible");
 await expect(button(page,"Accedi")).toBeVisible();
 await expect(page.getByText(recovery[0],{exact:true})).toHaveCount(0);
});

test("a key or codes answered after the page was hidden are discarded",async({page})=>{
 let release=()=>{};
 const held=new Promise<void>(resolve=>{release=resolve;});
 await backend(page,restricted,true,async(path,body,route)=>{
   if(path!=="auth/mfa/enrollment")return false;
   await held;return route.fulfill({json:{secret,uri}});
 });
 await page.goto("/");
 await button(page,"Show setup key").click();
 await visibility(page,"hidden");
 release();
 await page.waitForTimeout(200);
 await visibility(page,"visible");
 await expect(button(page,"Show setup key")).toBeVisible();
 await expect(page.getByRole("img",{name:"QR code for the authenticator app"})).toHaveCount(0);
});

test("the account page replaces the authenticator and creates new recovery codes",async({page})=>{
 let refuse=true;
 const api=await backend(page,me,true,(path,body,route,api)=>{
   if(path==="auth/mfa")return route.fulfill({json:{enrolled:true,recoveryCodesRemaining:7}});
   if(path==="auth/mfa/recovery-codes"){
     if(refuse){refuse=false;return route.fulfill({status:400,json:{code:"mfa_invalid"}});}
     return route.fulfill({json:{recoveryCodes:recovery}});
   }
   if(path==="auth/mfa/enrollment")return route.fulfill({json:{secret,uri}});
   if(path==="auth/mfa/confirm"){api.signedIn=false;return route.fulfill({json:{recoveryCodes:recovery}});}
   return false;
 });
 await page.goto("/");
 await button(page,"Account section").click();
 await button(page,"Load second factor status").click();
 await expect(page.getByText("Unused recovery codes: 7",{exact:true})).toBeVisible();
 const confirmation=field(page,"Password to confirm"),code=field(page,"Code to confirm");

 await button(page,"New recovery codes").click();
 const create=button(page,"Create new codes");
 await expect(create).toBeDisabled();
 await confirmation.fill(password);await expect(create).toBeDisabled();
 await code.fill("123456");await create.click();
 // A wrong confirmation code keeps the session.
 await expect(page.getByText("Code not accepted.",{exact:false})).toBeVisible();
 await expect(confirmation).toHaveValue("");await expect(code).toHaveValue("");
 await confirmation.fill(password);await code.fill("123456");await create.click();
 await expect(page.getByText(recovery[9],{exact:true})).toBeVisible();
 await button(page,"I saved the codes").click();
 await expect(page.getByText(recovery[9],{exact:true})).toHaveCount(0);
 await expect(button(page,"Account section")).toBeVisible();

 await button(page,"Replace authenticator").click();
 await expect(page.getByText("ends every session",{exact:false})).toBeVisible();
 await confirmation.fill(password);await code.fill("123456");await button(page,"Continue").click();
 await expect(page.getByRole("img",{name:"QR code for the authenticator app",exact:true})).toBeVisible();
 await field(page,"Code from the app").fill("654321");await button(page,"Confirm code").click();
 await expect(page.getByText("Save your recovery codes",{exact:true})).toBeVisible();
 await button(page,"I saved the codes").click();
 await expect(button(page,"Sign in")).toBeVisible();
 expect(api.writes).toEqual([
   {path:"auth/mfa/recovery-codes",body:{password,code:"123456"}},
   {path:"auth/mfa/recovery-codes",body:{password,code:"123456"}},
   {path:"auth/mfa/enrollment",body:{password,code:"123456"}},
   {path:"auth/mfa/confirm",body:{code:"654321"}}]);
 expect(await stored(page)).not.toContain("synthetic-");
});

test("second factor events have audit labels in both languages",async({page})=>{
 const labels=[["mfa_enrolled","Second factor set up","Secondo fattore configurato"],
   ["mfa_replaced","Authenticator replaced","App di autenticazione sostituita"],
   ["recovery_code_used","Recovery code used","Codice di recupero usato"],
   ["recovery_codes_regenerated","Recovery codes regenerated","Codici di recupero rigenerati"]];
 await backend(page,me,true,(path,body,route)=>path.endsWith("current/audit")&&route.fulfill({json:labels.map(([action],i)=>({
   id:i+"5555555-4444-4444-8444-444444444444",tenantId,actorTenantId:tenantId,actorAdministratorId:id,targetAdministratorId:id,
   action:"administrator."+action,occurredAt:"2026-01-01T00:00:00Z"}))}));
 await page.goto("/");
 await button(page,"Audit section").click();
 await button(page,"Load latest 50 events").click();
 for(const [,english] of labels)await expect(page.getByText(english,{exact:true})).toBeVisible();
 await button(page,"Italiano").click();
 for(const [,,italian] of labels)await expect(page.getByText(italian,{exact:true})).toBeVisible();
});
