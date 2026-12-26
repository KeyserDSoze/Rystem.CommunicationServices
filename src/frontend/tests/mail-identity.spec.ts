import {test,expect,Page} from "@playwright/test";

// The tenant administrator's side of mail users' sign-in: identity providers, one-time codes and linked identities.
const tenantId="22222222-2222-4222-8222-222222222222",annaId="44444444-4444-4444-8444-444444444444",
  providerId="99999999-9999-4999-8999-999999999999",linkId="88888888-8888-4888-8888-888888888888";
const code="rymi_abcdefgh234567abcdefgh234567ab";
const provider=(over:Record<string,unknown>={})=>({id:providerId,name:"Contoso ID",issuer:"https://id.contoso.test/v2.0",
  clientId:"web-client",audiences:["api://mail"],requiredScope:"mail.access",algorithms:["RS256"],linkByEmail:false,enabled:true,...over});

async function server(page:Page,state:{providers?:object[];links?:object[];page?:boolean;refuse?:{status:number;code:string}}={}){
  const posts:{path:string;body:unknown}[]=[];
  let providers=state.providers??[],links=state.links??[];
  const site=state.page===false?{redirectUri:null,userPageUrl:null}
    :{redirectUri:"https://mail.example.test/api/user/oidc/callback",userPageUrl:"https://mail.example.test/user"};
  await page.route("**/api/admin/**",async route=>{
    const request=route.request(),path=new URL(request.url()).pathname;
    if(path.endsWith("/auth/me"))return route.fulfill({json:{id:annaId,tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    if(!path.startsWith("/api/admin/mail"))return route.fulfill({json:[]});
    const name=path.slice("/api/admin/mail/".length);
    if(request.method()==="POST"){
      expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
      const body=request.postDataJSON();posts.push({path:name,body});
      if(state.refuse)return route.fulfill({status:state.refuse.status,json:{code:state.refuse.code}});
      if(name==="identity-providers"){providers=[...providers,provider(body)];return route.fulfill({status:201,json:{id:providerId}});}
      if(name===`identity-providers/${providerId}/check`)return route.fulfill({json:{reachable:false}});
      if(name===`identity-providers/${providerId}/delete`){providers=[];return route.fulfill({status:204});}
      if(name===`users/${annaId}/invitations`)return route.fulfill({status:201,json:{code,expiresAt:"2026-05-04T10:00:00Z",url:site.userPageUrl}});
      if(name===`users/${annaId}/identities`){links=[{id:linkId,providerId,providerName:"Contoso ID",subject:body.subject,createdBy:"administrator",
        createdAt:"2026-05-01T10:00:00Z",lastUsedAt:null}];return route.fulfill({status:201,json:{id:linkId}});}
      if(name===`identities/${linkId}/delete`){links=[];return route.fulfill({status:204});}
      return route.fulfill({status:204});
    }
    if(name==="users")return route.fulfill({json:{users:[{id:annaId,login:"anna",displayName:"Anna Rossi",enabled:true}]}});
    if(name==="identity-providers")return route.fulfill({json:{...site,providers}});
    if(name===`users/${annaId}/identities`)return route.fulfill({json:{identities:links}});
    return route.fulfill({status:404});
  });
  return posts;
}
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const field=(page:Page,name:string)=>page.getByLabel(name,{exact:true});
const openUsers=async(page:Page)=>{await page.goto("/");await button(page,"Mailbox users section").click();};

test("an identity provider is added with the address to register at the provider",async({page})=>{
  const posts=await server(page);
  await openUsers(page);
  await button(page,"Sign-in with your organization").click();
  await expect(page.getByText("https://mail.example.test/api/user/oidc/callback",{exact:true})).toBeVisible();
  await expect(button(page,"Add identity provider")).toBeDisabled();
  await field(page,"Name shown to users").fill("Contoso ID");
  await field(page,"Issuer address (https)").fill("https://id.contoso.test/v2.0");
  await field(page,"Client ID of the settings page").fill("web-client");
  await field(page,"Accepted audiences of mail program tokens").fill("api://mail");
  await field(page,"Required scope (optional)").fill("mail.access");
  await button(page,"Add identity provider").click();
  await expect(page.getByText("https://id.contoso.test/v2.0",{exact:true})).toBeVisible();
  expect(posts).toEqual([{path:"identity-providers",body:{name:"Contoso ID",issuer:"https://id.contoso.test/v2.0",clientId:"web-client",
    audiences:["api://mail"],requiredScope:"mail.access",algorithms:["RS256"],linkByEmail:false,enabled:true}}]);
  await button(page,"Check Contoso ID").click();
  await expect(page.getByText("The provider cannot be read. Check the issuer address.",{exact:true})).toBeVisible();
  await button(page,"Remove Contoso ID").click();
  await expect(page.getByText("Linked identities and their sessions stop working.",{exact:false})).toBeVisible();
  await button(page,"Confirm removal").click();
  await expect(page.getByText("No identity provider yet.",{exact:true})).toBeVisible();
});

test("accepting the page's own client as audience needs a required scope",async({page})=>{
  await server(page);
  await openUsers(page);
  await button(page,"Sign-in with your organization").click();
  await field(page,"Name shown to users").fill("Contoso ID");
  await field(page,"Issuer address (https)").fill("https://id.contoso.test/v2.0");
  await field(page,"Client ID of the settings page").fill("web-client");
  await field(page,"Accepted audiences of mail program tokens").fill("web-client");
  await expect(page.getByText("A required scope is needed when the client ID is also an accepted audience.",{exact:true})).toBeVisible();
  await expect(button(page,"Add identity provider")).toBeDisabled();
  await field(page,"Required scope (optional)").fill("mail.access");
  await expect(button(page,"Add identity provider")).toBeEnabled();
  await expect(page.getByText("Do not use it with providers of personal accounts.",{exact:false})).toBeVisible();
});

test("a provider is changed and switched off, its issuer stays",async({page})=>{
  const posts=await server(page,{providers:[provider()]});
  await openUsers(page);
  await button(page,"Sign-in with your organization").click();
  await button(page,"Edit Contoso ID").click();
  await expect(field(page,"Issuer address (https)")).toHaveCount(0);
  await expect(field(page,"Client ID of the settings page")).toHaveValue("web-client");
  await field(page,"Client ID of the settings page").fill("web-client-2");
  await button(page,"Link by verified email address").click();
  await button(page,"ES256").click();
  await button(page,"Save identity provider").click();
  await expect(button(page,"Disable Contoso ID")).toBeVisible();
  await button(page,"Disable Contoso ID").click();
  await expect.poll(()=>posts.length).toBe(2);
  const body={name:"Contoso ID",issuer:"https://id.contoso.test/v2.0",clientId:"web-client-2",audiences:["api://mail"],
    requiredScope:"mail.access",algorithms:["RS256","ES256"],linkByEmail:true,enabled:true};
  expect(posts).toEqual([{path:`identity-providers/${providerId}`,body},
    {path:`identity-providers/${providerId}`,body:{...provider(),id:undefined,enabled:false}}]);
});

test("a one-time code is shown once with the address of the page",async({page})=>{
  const posts=await server(page);
  await openUsers(page);
  await button(page,"Sign-in of Anna Rossi").click();
  await expect(page.getByTestId("invitation-notice")).toContainText("Anna Rossi will be told");
  await expect(page.getByTestId("invitation-notice")).toContainText("App passwords already created stay until revoked.");
  await button(page,"Create one-time code").click();
  await expect(page.getByText(code,{exact:true})).toBeVisible();
  await expect(page.getByText("https://mail.example.test/user",{exact:true})).toBeVisible();
  await expect(page.getByRole("alert")).toContainText("It is shown only this time.");
  await button(page,"I have copied it").click();
  await expect(page.getByText(code,{exact:true})).toHaveCount(0);
  expect(posts).toEqual([{path:`users/${annaId}/invitations`,body:{}}]);
});

test("an identity is linked by its subject and unlinked",async({page})=>{
  const posts=await server(page,{providers:[provider()]});
  await openUsers(page);
  await button(page,"Sign-in of Anna Rossi").click();
  await expect(page.getByText("No linked identity.",{exact:true})).toBeVisible();
  await button(page,"Contoso ID").click();
  await field(page,"Subject identifier at the provider").fill("abc-123");
  await button(page,"Link identity").click();
  await expect(page.getByText("abc-123",{exact:true})).toBeVisible();
  await button(page,"Unlink abc-123").click();
  await button(page,"Confirm unlink").click();
  await expect(page.getByText("No linked identity.",{exact:true})).toBeVisible();
  expect(posts).toEqual([{path:`users/${annaId}/identities`,body:{providerId,subject:"abc-123"}},{path:`identities/${linkId}/delete`,body:{}}]);
});

test("without a public page codes are explained, in Italian too",async({page})=>{
  await server(page,{page:false,refuse:{status:409,code:"feature_disabled"}});
  await openUsers(page);
  await button(page,"Sign-in of Anna Rossi").click();
  await expect(page.getByText("The mail settings page is not published by the platform operator yet, so codes cannot be used.",{exact:true})).toBeVisible();
  await expect(button(page,"Create one-time code")).toBeDisabled();
  await button(page,"Italiano").click();
  await expect(page.getByText("La pagina delle impostazioni di posta non è ancora pubblicata dal gestore della piattaforma, quindi i codici non si possono usare.",{exact:true})).toBeVisible();
});
