import {test,expect,Page} from "@playwright/test";
const uuid=(n:number)=>`${String(n).repeat(8)}-${String(n).repeat(4)}-4${String(n).repeat(3)}-8${String(n).repeat(3)}-${String(n).repeat(12)}`;
const adminId=uuid(1),tenantId=uuid(2),domainId=uuid(3),senderId=uuid(4),groupId=uuid(5),keyId=uuid(6),dkimId=uuid(7),otherId=uuid(8);
const selector="s"+dkimId.replace(/-/g,"");
const secret="rystem_v1_"+keyId.replace(/-/g,"")+"."+"ab".repeat(32);
const dkimValue="v=DKIM1; k=rsa; h=sha256; p=QUJDRA==";
const createdAt="2026-01-01T00:00:00Z",future="2099-01-01T12:00:00Z",past="2020-01-01T12:00:00Z";
const domain={id:domainId,name:"example.test",txtName:"_rystem-verification.example.test",txtValue:"synthetic-proof",
 verified:true,verifiedUntil:future as string|null,claimed:true,enabled:true};
const key={id:keyId,name:"Application",createdAt,expiresAt:future,revokedAt:null,replacedBy:null,grants:[{action:"email.send",target:"sender",targetId:senderId}]};

async function portal(page:Page,platform=false,domains=[domain]){
 await page.route("**/api/admin/**",async route=>{
   const request=route.request(),path=new URL(request.url()).pathname,post=request.method()==="POST";
   const json=(value:unknown,status=200)=>route.fulfill({status,json:value});
   if(path.endsWith("/auth/me"))return json({id:adminId,tenantId,username:"synthetic",mustChangePassword:false,isPlatformAdministrator:platform});
   if(path.endsWith("/auth/csrf"))return json({token:"synthetic-csrf"});
   if(path.endsWith("/organizations"))return post?json({id:otherId,name:"Created",createdAt},201):
     json([{id:tenantId,name:"Platform",createdAt,active:true}]);
   if(path.endsWith("/domains"))return json(domains);
   if(path.endsWith("/dkim"))return json([{id:dkimId,domainId,selector,txtName:selector+"._domainkey.example.test",txtValue:dkimValue,
     txtSegments:[dkimValue],publicKey:"QUJDRA==",createdAt,status:"active",publicationVerified:true,publicationVerifiedUntil:future}]);
   if(path.endsWith("/senders"))return json([{id:senderId,domainId,address:"sales@example.test",enabled:true,version:0,displayName:null,profileVersion:0}]);
   if(path.endsWith("/sender-groups"))return json([{id:groupId,name:"Operations",enabled:true,version:0,senderIds:[senderId]}]);
   if(path.endsWith("/api-keys"))return post?json({key,secret},201):json([key]);
   return route.fulfill({status:404});
 });
 await page.goto("/");
}
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const text=(page:Page,value:string)=>page.getByText(value,{exact:true});
const open=async(page:Page,section:string,load:string)=>{await button(page,section).click();await button(page,load).click();};
// The full value is on screen, and its control puts exactly that value on the clipboard.
async function copies(page:Page,label:string,value:string){
 await expect(text(page,value).first()).toBeVisible();
 await page.evaluate(()=>navigator.clipboard.writeText(""));
 await button(page,"Copy "+label).click();
 await expect.poll(()=>page.evaluate(()=>navigator.clipboard.readText())).toBe(value);
}

test.beforeEach(async({context})=>{await context.grantPermissions(["clipboard-read","clipboard-write"]);});

test("organization, domain, DKIM, sender, group and key identifiers are shown in full and copied",async({page})=>{
 await portal(page);
 await copies(page,"Current organization ID",tenantId);
 await open(page,"Domains section","Load domains");
 await copies(page,"Domain ID",domainId);
 await copies(page,"TXT record name",domain.txtName);
 await copies(page,"TXT record value",domain.txtValue);
 await button(page,"Load DKIM keys").click();
 await copies(page,"DKIM TXT name",selector+"._domainkey.example.test");
 await copies(page,"DKIM TXT value",dkimValue);
 await open(page,"Senders section","Load senders");
 await copies(page,"Sender ID",senderId);
 await open(page,"Sender groups section","Load sender groups");
 await copies(page,"Group ID",groupId);
 await open(page,"API keys section","Load API keys");
 await copies(page,"API key ID",keyId);
});

test("the one-time secret is copied and gone once dismissed",async({page})=>{
 await portal(page);
 await button(page,"API keys section").click();
 await button(page,"New API key").click();
 await page.getByLabel("Key name",{exact:true}).fill("Application");
 await button(page,"sales@example.test").click();
 await button(page,"Issue key").click();
 await copies(page,"API key secret",secret);
 await button(page,"Hide credential permanently").click();
 await expect(text(page,secret)).toHaveCount(0);
 await expect(button(page,"Copy API key secret")).toHaveCount(0);
});

test("the platform administrator copies organization identifiers",async({page})=>{
 await portal(page,true);
 await open(page,"Organizations section","Load organizations");
 await copies(page,"Organization ID",tenantId);
 await page.getByLabel("Organization name",{exact:true}).fill("Created");
 await page.getByLabel("Initial administrator username",{exact:true}).fill("admin");
 await page.getByLabel("Temporary password",{exact:true}).fill("temporary-password-value");
 await page.getByLabel("Confirm temporary password",{exact:true}).fill("temporary-password-value");
 await button(page,"Create organization").click();
 await copies(page,"New organization ID",otherId);
});

for(const [name,script] of [
 ["missing",()=>Object.defineProperty(navigator,"clipboard",{value:undefined})],
 ["refused",()=>Object.defineProperty(navigator,"clipboard",{value:{writeText:()=>Promise.reject(new Error("denied"))}})]
] as const){
 test(`a ${name} clipboard leaves the value selectable and says so`,async({page})=>{
   await page.addInitScript(script);
   await portal(page);
   await button(page,"Copy Current organization ID").click();
   await expect(text(page,"Copy is not available here. Select the text and copy it.")).toBeVisible();
   await expect(text(page,tenantId)).toBeVisible();
   expect(await text(page,tenantId).evaluate(x=>getComputedStyle(x).userSelect)).not.toBe("none");
   await button(page,"Italiano").click();
   await expect(text(page,"Copia non disponibile qui. Seleziona il testo e copialo.")).toBeVisible();
 });
}

test("domain ownership proofs show when they expire or expired",async({page})=>{
 await portal(page,false,[domain,{...domain,id:otherId,name:"old.test",verified:false,verifiedUntil:past},
   {...domain,id:adminId,name:"new.test",verified:false,verifiedUntil:null}]);
 await open(page,"Domains section","Load domains");
 const local=(value:string)=>page.evaluate(x=>new Date(x).toLocaleString("en"),value);
 await expect(text(page,"Ownership proof valid until: "+await local(future))).toHaveCount(1);
 await expect(text(page,"Ownership proof expired: "+await local(past))).toHaveCount(1);
 await expect(page.getByText(/Ownership proof/)).toHaveCount(2);
});
