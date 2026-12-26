import {test,expect,Page} from "@playwright/test";

// The page of a mail user (not an administrator) at /user, against intercepted answers.
const phoneId="77777777-7777-4777-8777-777777777777",newId="88888888-8888-4888-8888-888888888888",
  providerId="99999999-9999-4999-8999-999999999999";
const secret="rym_abcdefgh234567abcdefgh234567abcdef",code="rymi_abcdefgh234567abcdefgh234567ab";
const connection={imap:{host:"imap.platform.test",port:993,security:"tls"},
  submission:{host:"smtp.platform.test",port:465,security:"tls",startTlsPort:587}};
const entry=(over:Record<string,unknown>={})=>({id:phoneId,name:"Phone",scopes:["imap","smtp"],createdAt:"2026-05-01T10:00:00Z",
  expiresAt:null,revokedAt:null,lastUsedAt:"2026-05-02T08:30:00Z",lastUsedProtocol:"imap",...over});

async function server(page:Page,state:{signedIn?:boolean;providers?:object[];refuse?:{status:number;code:string};
  passwords?:object[];expired?:boolean;unlinked?:string}={}){
  const posts:{path:string;body:unknown;csrf:string|undefined}[]=[];
  let signedIn=state.signedIn??false,passwords=state.passwords??[];
  await page.route("**/api/admin/**",route=>route.fulfill({status:418}));
  await page.route("**/api/user/**",async route=>{
    const request=route.request(),path=new URL(request.url()).pathname.slice("/api/user/".length);
    const unauthorized=()=>route.fulfill({status:401,json:{code:"unauthorized"}});
    if(request.method()==="GET"){
      if(path==="oidc/unlinked")return state.unlinked?route.fulfill({json:{subject:state.unlinked}}):route.fulfill({status:404,json:{code:"not_found"}});
      if(!signedIn)return unauthorized();
      if(path==="session")return route.fulfill({json:{address:"anna@example.test",displayName:"Anna Rossi",method:"invitation",
        expiresAt:"2030-01-01T00:00:00Z",csrfToken:"synthetic-user-csrf",connection}});
      return route.fulfill({json:{appPasswords:passwords}});
    }
    const body=request.postDataJSON();
    posts.push({path,body,csrf:request.headers()["x-csrf-token"]});
    if(state.expired&&path.startsWith("app-passwords")){signedIn=false;return unauthorized();}
    if(state.refuse)return route.fulfill({status:state.refuse.status,json:{code:state.refuse.code}});
    if(path==="sign-in/options")return route.fulfill({json:{providers:state.providers??[]}});
    if(path==="oidc/start")return route.fulfill({json:{url:"https://id.contoso.test/authorize?state=synthetic"}});
    if(path==="invitation"){signedIn=true;return route.fulfill({status:204});}
    if(path==="sign-out"){signedIn=false;return route.fulfill({status:204});}
    if(path==="app-passwords"){
      passwords=[entry({id:newId,name:body.name,scopes:body.scopes,lastUsedAt:null,lastUsedProtocol:null}),...passwords];
      return route.fulfill({status:201,json:{id:newId,password:secret}});
    }
    passwords=passwords.map(x=>({...x,revokedAt:"2026-05-03T00:00:00Z"}));
    return route.fulfill({status:204});
  });
  return posts;
}
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const field=(page:Page,name:string)=>page.getByLabel(name,{exact:true});

test("a user with a one-time code signs in, sees the settings and nothing of the portal",async({page})=>{
  const posts=await server(page);
  await page.goto("/user");
  await expect(page.getByRole("heading",{name:"Mail settings"})).toBeVisible();
  await expect(field(page,"Password")).toHaveCount(0);
  await field(page,"Your email address").fill("anna@example.test");
  await button(page,"Continue").click();
  await expect(page.getByText("Ask your administrator for a one-time code.",{exact:false})).toBeVisible();
  await field(page,"One-time code").fill(code);
  await button(page,"Sign in with the code").click();
  await expect(page.getByText("Signed in as anna@example.test",{exact:true})).toBeVisible();
  const settings=page.getByTestId("mail-connection");
  await expect(settings).toContainText("imap.platform.test");
  await expect(settings).toContainText("Port 993, encryption SSL/TLS");
  await expect(settings).toContainText("smtp.platform.test");
  await expect(settings).toContainText("Password: an app password, not any other password.");
  expect(posts.map(x=>x.path)).toEqual(["sign-in/options","invitation"]);
  expect(posts[1].body).toEqual({address:"anna@example.test",code});
});

test("the organization's sign-in is offered and followed",async({page})=>{
  const posts=await server(page,{providers:[{id:providerId,name:"Contoso ID"}]});
  await page.route("https://id.contoso.test/**",route=>route.fulfill({contentType:"text/html",body:"<h1>Provider</h1>"}));
  await page.goto("/user");
  await field(page,"Your email address").fill("anna@example.test");
  await button(page,"Continue").click();
  await button(page,"Sign in with Contoso ID").click();
  await expect(page.getByRole("heading",{name:"Provider"})).toBeVisible();
  expect(posts[1]).toMatchObject({path:"oidc/start",body:{address:"anna@example.test",providerId}});
});

test("an app password is created with the session's token, shown once and revoked",async({page})=>{
  const posts=await server(page,{signedIn:true,passwords:[entry()]});
  await page.goto("/user");
  await expect(page.getByText("Phone",{exact:true})).toBeVisible();
  await field(page,"Name of the device or program").fill("Laptop");
  await button(page,"Send mail ✓").click();
  await button(page,"90 days").click();
  await expect(page.getByTestId("app-password-notice")).toContainText("A message about it is put in your inbox.");
  await button(page,"Create app password").click();
  await expect(page.getByRole("alert")).toContainText("It is shown only this time.");
  await expect(page.getByText(secret,{exact:true})).toBeVisible();
  await button(page,"I have copied it").click();
  await expect(page.getByText(secret,{exact:true})).toHaveCount(0);
  await button(page,"Revoke Phone").click();
  await button(page,"Confirm revocation").click();
  await expect(page.getByText("Revoked",{exact:true}).first()).toBeVisible();
  expect(posts).toEqual([{path:"app-passwords",body:{name:"Laptop",scopes:["imap"],expiresInDays:90},csrf:"synthetic-user-csrf"},
    {path:`app-passwords/${phoneId}/revoke`,body:{},csrf:"synthetic-user-csrf"}]);
});

test("signing out and an ended session both return to the sign-in",async({page})=>{
  const posts=await server(page,{signedIn:true});
  await page.goto("/user");
  await button(page,"Sign out").click();
  await expect(field(page,"Your email address")).toBeVisible();
  expect(posts).toEqual([{path:"sign-out",body:{},csrf:"synthetic-user-csrf"}]);

  const second=await server(page,{signedIn:true,expired:true});
  await page.goto("/user");
  await field(page,"Name of the device or program").fill("Tablet");
  await button(page,"Create app password").click();
  await expect(field(page,"Your email address")).toBeVisible();
  await expect(page.getByRole("alert")).toContainText("session");
  expect(second).toHaveLength(1);
});

for(const [fragment,english,italian] of [
  ["signin=failed","The sign-in with your organization did not succeed.","L’accesso con la tua organizzazione non è riuscito."],
  ["signin=unavailable","Your organization's sign-in cannot be reached now. Try again later.","L’accesso della tua organizzazione non è raggiungibile ora. Riprova più tardi."],
  ["signin=not_linked","is not linked to a mailbox yet","non è ancora collegato a una casella"]] as const){
  test(`the answer of the provider is explained: ${fragment}`,async({page})=>{
    await server(page,{unlinked:"abc-123"});
    await page.goto("/user#"+fragment);
    await expect(page.getByRole("alert")).toContainText(english);
    if(fragment.includes("not_linked"))await expect(page.getByText("abc-123",{exact:true})).toBeVisible();
    // It is said once: the address bar keeps nothing of it.
    await expect.poll(()=>new URL(page.url()).hash).toBe("");
    await button(page,"Italiano").click();
    await expect(page.getByRole("alert")).toContainText(italian);
  });
}

for(const [refusal,english] of [["sign_in_failed","The code or the address is not right, or the code can no longer be used."],
  ["throttled","Too many attempts"]] as const){
  test(`a refused code explains ${refusal}`,async({page})=>{
    await server(page);
    await page.goto("/user");
    await field(page,"Your email address").fill("anna@example.test");
    await button(page,"Continue").click();
    await page.route("**/api/user/invitation",route=>route.fulfill({status:refusal==="throttled"?429:401,json:{code:refusal}}));
    await field(page,"One-time code").fill(code);
    await button(page,"Sign in with the code").click();
    await expect(page.getByRole("alert")).toContainText(english);
  });
}

test("an identifier written into a link is never shown",async({page})=>{
  await server(page);
  await page.goto("/user#signin=not_linked&subject=attacker");
  await expect(page.getByRole("alert")).toContainText("is not linked to a mailbox yet");
  await expect(page.getByText("attacker")).toHaveCount(0);
});

test("the page works on a phone in Italian",async({page})=>{
  await page.setViewportSize({width:375,height:800});
  await server(page,{signedIn:true,passwords:[entry()]});
  await page.goto("/user");
  await button(page,"Italiano").click();
  await expect(page.getByRole("heading",{name:"Impostazioni di posta"})).toBeVisible();
  await expect(page.getByText("Password per le app",{exact:true})).toBeVisible();
  await expect(button(page,"Esci")).toBeVisible();
  expect(await page.evaluate(()=>document.documentElement.scrollWidth-window.innerWidth)).toBeLessThanOrEqual(0);
});
