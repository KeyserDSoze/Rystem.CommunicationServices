import {test,expect} from "@playwright/test";
const id="33333333-3333-4333-8333-333333333333",tenantId="22222222-2222-4222-8222-222222222222",first="44444444-4444-4444-8444-444444444444",second="55555555-5555-4555-8555-555555555555";
function key(idKey:string){
 const selector="s"+idKey.replace(/-/g,""),publicKey="QUJDRA==",txtValue="v=DKIM1; k=rsa; h=sha256; p="+publicKey;
 return {id:idKey,domainId:id,selector,txtName:selector+"._domainkey.example.test",txtValue,txtSegments:[txtValue],publicKey,createdAt:"2026-01-01T00:00:00Z",status:"pending",publicationVerified:false,publicationVerifiedUntil:null as string|null};
}
test("DKIM activation uses explicit expected active key and confirmation",async({page})=>{
 let keys:ReturnType<typeof key>[]=[];let activations=0,revocations=0;
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:{id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(path.endsWith("/domains"))return route.fulfill({json:[{id,name:"example.test",txtName:"_rystem-verification.example.test",txtValue:"proof",verified:true,verifiedUntil:null,claimed:true,enabled:true}]});
   if(req.method()==="POST"){
     expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");
     if(path.endsWith("/dkim")){const x=key(keys.length===0?first:second);keys.push(x);return route.fulfill({status:201,json:x});}
     const x=keys.find(k=>path.includes("/"+k.id+"/"));
     if(x&&path.endsWith("/verify")){x.publicationVerified=true;x.publicationVerifiedUntil="2099-01-01T00:00:00Z";return route.fulfill({json:x});}
     if(x&&path.endsWith("/activate")){const current=keys.find(k=>k.status==="active");expect(req.postDataJSON()).toEqual({expectedActiveKeyId:current?.id??null});if(current)current.status="retiring";x.status="active";activations++;return route.fulfill({status:204});}
     if(x&&path.endsWith("/revoke")){x.status="revoked";x.publicationVerified=false;x.publicationVerifiedUntil=null;revocations++;return route.fulfill({status:204});}
   }
   if(path.endsWith("/dkim"))return route.fulfill({json:keys});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Domains section",exact:true}).click();
 await page.getByRole("button",{name:"Load domains",exact:true}).click();
 await page.getByRole("button",{name:"Load DKIM keys",exact:true}).click();
 await page.getByRole("button",{name:"Generate pending DKIM key",exact:true}).click();
 await expect(page.getByRole("button",{name:"Activate DKIM key",exact:true})).toBeDisabled();
 await page.getByRole("button",{name:"Verify DKIM publication",exact:true}).click();
 await page.getByRole("button",{name:"Activate DKIM key",exact:true}).click();expect(activations).toBe(0);
 await page.getByRole("button",{name:"Confirm DKIM activation",exact:true}).click();
 await expect(page.getByText(key(first).selector+" · Active",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Generate pending DKIM key",exact:true}).click();
 const row=page.getByText(key(second).selector+" · Pending",{exact:true}).locator("..");
 await row.getByRole("button",{name:"Verify DKIM publication",exact:true}).click();
 await page.getByRole("button",{name:"Rotate to this key",exact:true}).click();
 await expect(page.getByText("Expected active key ID: "+first,{exact:true})).toBeVisible();expect(activations).toBe(1);
 await page.getByRole("button",{name:"Confirm DKIM activation",exact:true}).click();
 await expect(page.getByText(key(first).selector+" · Retiring",{exact:true})).toBeVisible();
 const retired=page.getByText(key(first).selector+" · Retiring",{exact:true}).locator("..");
 await retired.getByRole("button",{name:"Revoke DKIM key",exact:true}).click();expect(revocations).toBe(0);
 await page.getByRole("button",{name:"Confirm DKIM revocation",exact:true}).click();
 await expect(page.getByText(key(first).selector+" · Revoked",{exact:true})).toBeVisible();expect(activations).toBe(2);expect(revocations).toBe(1);
});
