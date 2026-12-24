import {test,expect} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222", senderId="44444444-4444-4444-8444-444444444444", groupId="66666666-6666-4666-8666-666666666666";
test("group mutations carry the returned version and explicit sender",async({page})=>{
 let group={id:groupId,name:"Operations",enabled:true,version:0,senderIds:[] as string[]};
 let created=false;
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname;
   if(path.endsWith("/auth/me")) return route.fulfill({json:{id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
   if(path.endsWith("/auth/csrf")) return route.fulfill({json:{token:"synthetic-csrf"}});
   if(req.method()==="POST"){
     expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");
     if(path.endsWith("/sender-groups")){expect(req.postDataJSON()).toEqual({name:"Operations"});created=true;return route.fulfill({status:201,json:group});}
     if(path.endsWith("/members/"+senderId)){const included=group.senderIds.length===0;expect(req.postDataJSON()).toEqual({included,expectedVersion:group.version});group={...group,version:group.version+1,senderIds:included?[senderId]:[]};return route.fulfill({json:group});}
     if(path.endsWith("/"+groupId+"/enabled")){expect(req.postDataJSON()).toEqual({enabled:false,expectedVersion:2});group={...group,enabled:false,version:3};return route.fulfill({json:group});}
   }
   if(path.endsWith("/sender-groups")) return route.fulfill({json:created?[group]:[]});
   if(path.endsWith("/senders")) return route.fulfill({json:[{id:senderId,domainId:"33333333-3333-4333-8333-333333333333",address:"sales@example.test",enabled:true,version:0,displayName:null,profileVersion:0}]});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Sender groups section",exact:true}).click();
 await page.getByRole("button",{name:"Load sender groups",exact:true}).click();
 await page.getByLabel("Group name",{exact:true}).fill("Operations");
 await page.getByRole("button",{name:"Create group",exact:true}).click();
 await page.getByRole("button",{name:"sales@example.test",exact:true}).click();
 await page.getByRole("button",{name:"Add selected sender",exact:true}).click();
 await expect(page.getByText("Enabled · Members: 1",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Remove member",exact:true}).click();
 await expect(page.getByText("Enabled · Members: 0",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Disable",exact:true}).click();
 await expect(page.getByText("Disabled · Members: 0",{exact:true})).toBeVisible();
});
