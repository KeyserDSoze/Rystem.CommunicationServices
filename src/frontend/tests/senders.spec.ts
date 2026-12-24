import {test,expect} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222",domainId="33333333-3333-4333-8333-333333333333";
const firstId="44444444-4444-4444-8444-444444444444",secondId="55555555-5555-4555-8555-555555555555";
type Sender={id:string;domainId:string;address:string;enabled:boolean;version:number;displayName:string|null;profileVersion:number};
test("sender display names can be set, renamed and removed against a profile version",async({page})=>{
 const domain={id:domainId,name:"example.test",txtName:"_rystem-verification.example.test",txtValue:"synthetic-proof",verified:true,verifiedUntil:null,claimed:true,enabled:true};
 const senders:Sender[]=[];
 const bodies:unknown[]=[];
 await page.route("**/api/admin/**",async route=>{
   const request=route.request(),path=new URL(request.url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:{id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(request.method()==="POST"){
     expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
     const body=request.postDataJSON();bodies.push(body);
     if(/[@<>]/.test(body.displayName??""))return route.fulfill({status:400});
     if(path.endsWith("/senders")){
       const created={id:senders.length?secondId:firstId,domainId,address:body.address,enabled:true,version:0,displayName:body.displayName??null,profileVersion:0};
       senders.push(created);return route.fulfill({status:201,json:created});
     }
     const target=senders.find(x=>path.endsWith("/senders/"+x.id+"/display-name"));
     if(target){
       if(body.expectedVersion!==target.profileVersion)return route.fulfill({status:409});
       target.displayName=body.displayName;target.profileVersion++;return route.fulfill({json:target});
     }
   }
   if(path.endsWith("/domains"))return route.fulfill({json:[domain]});
   if(path.endsWith("/senders"))return route.fulfill({json:senders});
   return route.fulfill({status:404});
 });
 const button=(name:string)=>page.getByRole("button",{name,exact:true});
 const text=(value:string)=>page.getByText(value,{exact:true});
 await page.goto("/");
 await button("Senders section").click();
 await button("Load senders").click();
 await button("example.test").click();
 const address=page.getByLabel("Sender address",{exact:true}),name=page.getByLabel("Display name (optional)",{exact:true});

 await address.fill("sales@example.test");
 await name.fill("billing@example.test");
 await button("Create sender").click();
 await expect(text("The request was not accepted. Check the information entered.")).toBeVisible();
 await expect(text("No senders registered.")).toBeVisible();
 await name.fill("Acme Billing");
 await button("Create sender").click();
 await expect(text("Acme Billing")).toBeVisible();
 expect(bodies.at(-1)).toEqual({domainId,address:"sales@example.test",displayName:"Acme Billing"});
 await expect(name).toHaveValue("");
 await address.fill("info@example.test");
 await name.fill("   ");
 await button("Create sender").click();
 await expect(text("No display name")).toBeVisible();
 expect(bodies.at(-1)).toEqual({domainId,address:"info@example.test"});

 const editor=page.getByLabel("New display name",{exact:true});
 await button("Edit name").first().click();
 await expect(editor).toHaveValue("Acme Billing");
 await editor.fill("Support Team");
 await button("Save name").click();
 await expect(text("Support Team")).toBeVisible();
 await expect(editor).toHaveCount(0);
 expect(bodies.at(-1)).toEqual({displayName:"Support Team",expectedVersion:0});

 await button("Edit name").first().click();
 await editor.fill("Acme <billing>");
 await button("Save name").click();
 await expect(text("The request was not accepted. Check the information entered.")).toBeVisible();
 await expect(text("Support Team")).toBeVisible();

 // Another administrator renames the sender first.
 senders[0].displayName="Changed Elsewhere";senders[0].profileVersion=5;
 await editor.fill("Mine");
 await button("Save name").click();
 await expect(text("The state changed or the operation is not allowed. Reload before trying again.")).toBeVisible();
 await button("Load senders").click();
 await expect(text("Changed Elsewhere")).toBeVisible();
 await expect(editor).toHaveCount(0);

 await button("Edit name").first().click();
 await button("Remove name").click();
 await expect(text("No display name")).toHaveCount(2);
 expect(bodies.at(-1)).toEqual({displayName:null,expectedVersion:5});

 await button("Italiano").click();
 await expect(text("Nessun nome visualizzato")).toHaveCount(2);
 await expect(page.getByLabel("Nome visualizzato (facoltativo)",{exact:true})).toBeVisible();
 await button("Modifica nome").first().click();
 await expect(button("Rimuovi nome")).toHaveCount(0);
 await page.getByLabel("Nuovo nome visualizzato",{exact:true}).fill("Assistenza Clienti");
 await button("Annulla").click();
 await button("Modifica nome").first().click();
 await page.getByLabel("Nuovo nome visualizzato",{exact:true}).fill("Ufficio Fatturazione");
 await button("Salva nome").click();
 await expect(text("Ufficio Fatturazione")).toBeVisible();
 expect(bodies.at(-1)).toEqual({displayName:"Ufficio Fatturazione",expectedVersion:6});
 expect(await page.evaluate(()=>JSON.stringify([localStorage,sessionStorage]))).not.toContain("example.test");
});
