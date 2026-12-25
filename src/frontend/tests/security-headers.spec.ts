import {test,expect,Page} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222",domainId="33333333-3333-4333-8333-333333333333";
const senderId="44444444-4444-4444-8444-444444444444",groupId="66666666-6666-4666-8666-666666666666",keyId="55555555-5555-4555-8555-555555555555";
const adminId="11111111-1111-4111-8111-111111111111";
const expected:Record<string,string>={
 "strict-transport-security":"max-age=31536000",
 "content-security-policy":"default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; manifest-src 'self'; worker-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; object-src 'none'",
 "permissions-policy":"camera=(), microphone=(), geolocation=(), payment=(), usb=()",
 "cross-origin-opener-policy":"same-origin",
 "cross-origin-resource-policy":"same-origin",
 "cache-control":"no-store",
 "x-content-type-options":"nosniff",
 "x-frame-options":"DENY",
 "referrer-policy":"no-referrer"
};

async function watch(page:Page):Promise<string[]> {
 const problems:string[]=[];
 page.on("console",message=>{if(/content security policy/i.test(message.text()))problems.push(message.text());});
 page.on("pageerror",error=>problems.push(error.message));
 await page.exposeFunction("reportViolation",(value:string)=>{problems.push(value);});
 await page.addInitScript(()=>document.addEventListener("securitypolicyviolation",e=>
   (window as unknown as {reportViolation:(value:string)=>void}).reportViolation(e.violatedDirective+" "+e.blockedURI)));
 return problems;
}
async function mock(page:Page,platform:boolean){
 const domain={id:domainId,name:"example.test",txtName:"_rystem-verification.example.test",txtValue:"synthetic-proof",verified:true,verifiedUntil:null,claimed:true,enabled:true};
 const grants=[{action:"email.send",target:"sender",targetId:senderId}];
 const key={id:keyId,name:"Integration",createdAt:"2026-01-01T00:00:00Z",expiresAt:"2099-01-01T00:00:00Z",revokedAt:null,replacedBy:null,grants};
 const selector="s"+keyId.replace(/-/g,""),txtValue="v=DKIM1; k=rsa; h=sha256; p=QUJDRA==";
 await page.route("**/api/admin/**",async route=>{
   const path=new URL(route.request().url()).pathname,json=(value:unknown,status=200)=>route.fulfill({status,json:value});
   if(path.endsWith("/auth/me"))return json({id:adminId,tenantId,username:"synthetic",mustChangePassword:false,isPlatformAdministrator:platform});
   if(path.endsWith("/auth/csrf"))return json({token:"synthetic-csrf"});
   if(path.endsWith("/organizations/current"))return json({id:tenantId,name:"Example",createdAt:"2026-01-01T00:00:00Z"});
   if(path.endsWith("/organizations"))return json([{id:tenantId,name:"Platform",createdAt:"2026-01-01T00:00:00Z",active:true}]);
   if(path.endsWith("/administrators"))return json([{id:adminId,tenantId,username:"synthetic",enabled:true,mustChangePassword:false,isPlatformAdministrator:platform}]);
   if(path.endsWith("/audit"))return json([{id:keyId,tenantId,actorTenantId:tenantId,actorAdministratorId:adminId,targetAdministratorId:null,action:"organization.renamed",occurredAt:"2026-01-01T00:00:00Z"}]);
   if(path.endsWith("/domains"))return json([domain]);
   if(path.endsWith("/diagnostics"))return json({domainId,scope:"exact-owner-publication-only",spf:{status:"present"},dmarc:{status:"missing",policy:null,dkimAlignment:null,spfAlignment:null,testMode:null}});
   if(path.endsWith("/dkim"))return json([{id:keyId,domainId,selector,txtName:selector+"._domainkey.example.test",txtValue,txtSegments:[txtValue],publicKey:"QUJDRA==",createdAt:"2026-01-01T00:00:00Z",status:"active",publicationVerified:true,publicationVerifiedUntil:"2099-01-01T00:00:00Z"}]);
   if(path.endsWith("/senders"))return json([{id:senderId,domainId,address:"sales@example.test",enabled:true,version:0,displayName:"Sales",profileVersion:0}]);
   if(path.endsWith("/sender-groups"))return json([{id:groupId,name:"Operations",enabled:true,version:0,senderIds:[senderId]}]);
   if(path.endsWith("/api-keys"))return route.request().method()==="POST"
     ?json({key,secret:"rystem_v1_"+keyId.replace(/-/g,"")+"."+"a".repeat(64)},201):json([key]);
   const templateVersion={number:1,state:"published",revision:2,publishedAt:"2026-01-01T00:00:00Z",subject:"Hello {{name}}",
     htmlBody:"<p>Hello {{name}}</p>",textBody:"Hello {{name}}",textGenerated:true,sampleVariables:{name:"Ada"},variables:["name"],warnings:[],lists:[],flags:[]};
   if(path.endsWith("/email/templates"))return json([{id:keyId,name:"Welcome",currentVersion:1,draftVersion:null,archived:false,revision:2}]);
   if(path.endsWith("/email/templates/"+keyId))return json({id:keyId,name:"Welcome",currentVersion:1,draftVersion:null,archived:false,revision:2,
     usage:{allSenders:true,senderIds:[],allKeys:true,keyIds:[]},warnings:null,versions:[{number:1,state:"published",revision:2,publishedAt:"2026-01-01T00:00:00Z"}]});
   if(path.endsWith("/versions/1"))return json(templateVersion);
   if(path.endsWith("/preview"))return json({number:1,state:"published",subject:"Hello Ada",htmlBody:'<p style="color:red">Hello Ada</p><img src="https://cdn.acme-mail.com/x.png" alt="x">',textBody:"Hello Ada",textGenerated:true,warnings:[]});
   if(path.endsWith("/readiness"))return route.fulfill({status:404});
   if(path.endsWith("/suppressions/list"))return json({entries:[],nextAfter:null});
   if(path.endsWith("/suppressions/hold"))return json({held:false,hold:null});
   if(path.endsWith("/unsubscribes/list"))return json({entries:[],nextAfter:null});
   return route.fulfill({status:404});
 });
}

test("the portal is served with the admin edge headers",async({request})=>{
 const document=await request.get("/");
 const script=(await document.text()).match(/src="(\/_expo\/static\/[^"]+\.js)"/);
 expect(script).not.toBeNull();
 for(const response of [document,await request.get(script![1]),await request.get("/sw.js"),await request.get("/missing")]){
   const headers=response.headersArray();
   for(const [name,value] of Object.entries(expected))
     expect(headers.filter(x=>x.name.toLowerCase()===name).map(x=>x.value),name).toEqual([value]);
 }
});

for(const scheme of ["light","dark"] as const){
 test(`every section runs under the policy without violations (${scheme})`,async({page})=>{
   await page.emulateMedia({colorScheme:scheme});
   const problems=await watch(page);
   await mock(page,false);
   const click=(name:string)=>page.getByRole("button",{name,exact:true}).first().click();
   const shows=(value:string)=>expect(page.getByText(value,{exact:true}).first()).toBeVisible();
   await page.goto("/");
   await shows("Organization administrator");
   await expect.poll(()=>page.evaluate(async()=>!!(await navigator.serviceWorker.getRegistration("/"))?.active)).toBe(true);
   const cdp=await page.context().newCDPSession(page);
   await cdp.send("Page.getAppManifest");
   await click("Membership section");await shows("Enabled · Password changed");
   await click("Domains section");await click("Advanced: example.test");await click("Check SPF and DMARC publication");await shows("DMARC: Missing");
   await shows("Publication verified");
   await click("Senders section");await shows("sales@example.test");await click("Edit name");
   await click("Sender groups section");await shows("Operations");
   await click("API keys section");await shows("Integration");
   await click("New API key");await page.getByLabel("Key name",{exact:true}).fill("Integration");await click("sales@example.test");
   await click("Issue key");await click("Hide credential permanently");
   await click("Templates section");await click("Open Welcome");await click("Preview");await shows("Hello Ada");
   await expect(page.frameLocator("iframe").getByText("Hello Ada",{exact:true})).toBeVisible();
   await click("Suppressions section");await shows("No suppressions on this page.");
   await click("Audit section");await click("Show event details");
   await click("Account section");await shows("Your password");
   await click("Switch theme");await click("Italiano");await shows("La tua password");
   expect(problems).toEqual([]);
 });

 test(`platform sections run under the policy without violations (${scheme})`,async({page})=>{
   await page.emulateMedia({colorScheme:scheme});
   const problems=await watch(page);
   await mock(page,true);
   await page.goto("/");
   await page.getByRole("button",{name:"Organizations section",exact:true}).click();
   await expect(page.getByText("Platform",{exact:true})).toBeVisible();
   await page.getByRole("button",{name:"Account section",exact:true}).click();
   await expect(page.getByText("Your password",{exact:true})).toBeVisible();
   expect(problems).toEqual([]);
 });
}

test("second factor setup and its codes run under the policy",async({page})=>{
 const problems=await watch(page);
 const secret="GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
 await page.route("**/api/admin/**",async route=>{
   const path=new URL(route.request().url()).pathname,json=(value:unknown)=>route.fulfill({json:value});
   if(path.endsWith("/auth/me"))return json({id:adminId,tenantId,username:"synthetic",mustChangePassword:false,isPlatformAdministrator:false,mfaEnrollmentRequired:true,mfaVerified:false});
   if(path.endsWith("/auth/csrf"))return json({token:"synthetic-csrf"});
   if(path.endsWith("/mfa/enrollment"))return json({secret,uri:"otpauth://totp/Rystem:synthetic?secret="+secret+"&issuer=Rystem"});
   if(path.endsWith("/mfa/confirm"))return json({recoveryCodes:Array.from({length:10},(_,i)=>"AAAA-BBBB-CCCC-DDD"+"ABCDEFGHIJ"[i])});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Show setup key",exact:true}).click();
 await expect(page.getByRole("img",{name:"QR code for the authenticator app",exact:true})).toBeVisible();
 await page.getByLabel("Code from the app",{exact:true}).fill("123456");
 await page.getByRole("button",{name:"Confirm code",exact:true}).click();
 await expect(page.getByText("Save your recovery codes",{exact:true})).toBeVisible();
 expect(problems).toEqual([]);
});

test("the browser enforces the policy",async({page})=>{
 const problems=await watch(page);
 await mock(page,false);
 await page.goto("/");
 await expect(page.getByText("Organization administrator",{exact:true})).toBeVisible();
 await page.evaluate(()=>{const script=document.createElement("script");script.textContent="window.injected=true";document.body.append(script);});
 expect(await page.evaluate(()=>(window as unknown as {injected?:boolean}).injected)).toBeUndefined();
 await expect.poll(()=>problems.some(x=>x.startsWith("script-src"))).toBe(true);
});
