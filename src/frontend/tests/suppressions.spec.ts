import {test,expect} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222",rev="66666666-6666-4666-8666-666666666666",holdRev="77777777-7777-4777-8777-777777777777";
test("manual release requires reason and hold reconciliation is explicit",async({page})=>{
 const manual={address:"manual@example.test",createdAt:"2026-01-01T00:00:00Z",source:"manual",actorId:"11111111-1111-4111-8111-111111111111",revision:rev,canRelease:true};
 const hard={...manual,address:"hard@example.test",source:"hard_bounce",revision:"88888888-8888-4888-8888-888888888888",canRelease:false};
 let entries=[manual,hard],held=true,releases=0,reconciles=0;
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),url=new URL(req.url()),path=url.pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:{id:manual.actorId,tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(req.method()==="POST"){
     expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");expect(url.search).toBe("");
     if(path.endsWith("/unsubscribes/list"))return route.fulfill({json:{entries:[],nextAfter:null}});
     if(path.endsWith("/suppressions/list")){expect(req.postDataJSON()).toEqual({after:null,limit:50});return route.fulfill({json:{entries,nextAfter:null}});}
     if(path.endsWith("/suppressions/release")){expect(req.postDataJSON()).toEqual({address:manual.address,revision:rev,reason:"confirmed_error"});releases++;entries=[hard];return route.fulfill({status:204});}
     if(path.endsWith("/hold/reconcile")){expect(req.postDataJSON()).toEqual({revision:holdRev});reconciles++;held=false;return route.fulfill({json:{released:true,moved:1,remaining:0}});}
   }
   if(path.endsWith("/hold"))return route.fulfill({json:{held,hold:held?{revision:holdRev,heldAt:manual.createdAt,evidenceComplete:true,remaining:1}:null}});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Suppressions section",exact:true}).click();
 await expect(page.getByText("Protected from manual release.",{exact:true})).toBeVisible();
 await expect(page.getByRole("button",{name:"Review manual release",exact:true})).toHaveCount(1);
 await page.getByRole("button",{name:"Review manual release",exact:true}).click();
 await expect(page.getByRole("button",{name:"Confirm manual release",exact:true})).toBeDisabled();
 await page.getByRole("button",{name:"Confirmed error",exact:true}).click();
 expect(releases).toBe(0);
 await page.getByRole("button",{name:"Confirm manual release",exact:true}).click();
 await expect(page.getByText(manual.address,{exact:true})).toHaveCount(0);
 await page.getByRole("button",{name:"Review reconciliation",exact:true}).click();
 expect(reconciles).toBe(0);
 await page.getByRole("button",{name:"Confirm reconciliation",exact:true}).click();
 await expect(page.getByText("Bounce hold: Not held",{exact:true})).toBeVisible();
 expect(releases).toBe(1);expect(reconciles).toBe(1);
 expect(await page.evaluate(()=>JSON.stringify([localStorage,sessionStorage]))).not.toContain("example.test");
});

test("an address excluded after a spam complaint says so and cannot be released",async({page})=>{
 const entry={address:"angry@example.org",createdAt:"2026-01-01T00:00:00Z",source:"complaint",actorId:null,revision:rev,canRelease:false};
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:{id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(path.endsWith("/suppressions/list"))return route.fulfill({json:{entries:[entry],nextAfter:null}});
   if(path.endsWith("/unsubscribes/list"))return route.fulfill({json:{entries:[],nextAfter:null}});
   if(path.endsWith("/hold"))return route.fulfill({json:{held:false,hold:null}});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Suppressions section",exact:true}).click();
 await expect(page.getByText("angry@example.org",{exact:true})).toBeVisible();
 await expect(page.getByText(/^Spam complaint exclusion · /)).toBeVisible();
 await expect(page.getByText("The recipient marked one of your messages as spam. This address cannot be released.",{exact:true})).toBeVisible();
 await expect(page.getByRole("button",{name:"Review manual release",exact:true})).toHaveCount(0);
 await page.getByRole("button",{name:"Italiano",exact:true}).click();
 await expect(page.getByText(/^Esclusione per segnalazione di spam · /)).toBeVisible();
 await expect(page.getByText("Il destinatario ha indicato un tuo messaggio come spam. Questo indirizzo non si può rilasciare.",{exact:true})).toBeVisible();
});

test("the organization sees unsubscribed recipients and removes one after a warning",async({page})=>{
 const entry={senderAddress:"news@example.test",address:"gone@example.org",createdAt:"2026-01-01T00:00:00Z"};
 let entries=[entry];const removed:unknown[]=[];
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),url=new URL(req.url()),path=url.pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:{id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(req.method()==="POST"){
     expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");expect(url.search).toBe("");
     if(path.endsWith("/suppressions/list"))return route.fulfill({json:{entries:[],nextAfter:null}});
     if(path.endsWith("/unsubscribes/list")){expect(req.postDataJSON()).toEqual({after:null,limit:50});return route.fulfill({json:{entries,nextAfter:null}});}
     if(path.endsWith("/unsubscribes/remove")){removed.push(req.postDataJSON());entries=[];return route.fulfill({status:204});}
   }
   if(path.endsWith("/hold"))return route.fulfill({json:{held:false,hold:null}});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 const button=(name:string)=>page.getByRole("button",{name,exact:true});
 await button("Suppressions section").click();
 await expect(page.getByText("Unsubscribed recipients",{exact:true})).toBeVisible();
 await expect(page.getByText("gone@example.org",{exact:true})).toBeVisible();
 await expect(page.getByText(/^Sender: news@example.test/)).toBeVisible();
 await button("Remove from the list").click();
 await expect(page.getByText("Remove only if the recipient asked to receive these messages again.",{exact:true})).toBeVisible();
 expect(removed).toEqual([]);
 await button("Confirm removal").click();
 await expect(page.getByText("No unsubscribed recipients.",{exact:true})).toBeVisible();
 expect(removed).toEqual([{senderAddress:entry.senderAddress,address:entry.address}]);
 await button("Italiano").click();
 await expect(page.getByText("Destinatari disiscritti",{exact:true})).toBeVisible();
});
