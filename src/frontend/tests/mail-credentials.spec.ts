import {test,expect,Page} from "@playwright/test";

const tenantId="22222222-2222-4222-8222-222222222222",annaId="44444444-4444-4444-8444-444444444444",
  boxId="66666666-6666-4666-8666-666666666666",phoneId="77777777-7777-4777-8777-777777777777",newId="88888888-8888-4888-8888-888888888888";
const secret="rym_abcdefgh234567abcdefgh234567abcdef";

const entry=(over:Record<string,unknown>={})=>({id:phoneId,name:"Phone",scopes:["imap","smtp"],createdAt:"2026-05-01T10:00:00Z",
  expiresAt:null,revokedAt:null,lastUsedAt:"2026-05-02T08:30:00Z",lastUsedProtocol:"imap",...over});

async function server(page:Page,state:{connection?:object;passwords?:object[];boxes?:object[];refuse?:{status:number;code:string}}={}){
  const posts:{path:string;body:unknown}[]=[];
  let passwords=state.passwords??[];
  await page.route("**/api/admin/**",async route=>{
    const request=route.request(),path=new URL(request.url()).pathname;
    if(path.endsWith("/auth/me"))return route.fulfill({json:{id:annaId,tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    if(!path.startsWith("/api/admin/mail"))return route.fulfill({json:[]});
    const name=path.slice("/api/admin/mail/".length);
    if(request.method()==="POST"){
      expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
      const body=request.postDataJSON();posts.push({path:name,body});
      if(name===`users/${annaId}/app-passwords`){
        if(state.refuse)return route.fulfill({status:state.refuse.status,json:{code:state.refuse.code}});
        passwords=[entry({id:newId,name:body.name,scopes:body.scopes,lastUsedAt:null,lastUsedProtocol:null}),...passwords];
        return route.fulfill({status:201,json:{id:newId,password:secret}});
      }
      passwords=passwords.map(x=>({...x,revokedAt:"2026-05-03T00:00:00Z"}));
      return route.fulfill({status:204});
    }
    if(name==="users")return route.fulfill({json:{users:[{id:annaId,login:"anna",displayName:"Anna Rossi",enabled:true}]}});
    if(name==="mailboxes")return route.fulfill({json:{mailboxes:state.boxes??[{id:boxId,kind:"user",address:"anna@example.test",displayName:"Anna",
      ownerUserId:annaId,enabled:true,hold:false,usedBytes:0,quotaBytes:1073741824,messages:0,quotaMessages:1000,retentionDays:null}]}});
    if(name==="connection")return route.fulfill({json:state.connection??{imap:{host:"imap.platform.test",port:993,security:"tls"},
      submission:{host:"smtp.platform.test",port:465,security:"tls",startTlsPort:587}}});
    if(name===`users/${annaId}/app-passwords`)return route.fulfill({json:{appPasswords:passwords}});
    return route.fulfill({status:404});
  });
  return posts;
}
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const open=async(page:Page)=>{
  await page.goto("/");
  await button(page,"Mailbox users section").click();
  await button(page,"Mail programs and app passwords").click();
};

test("the settings for a mail program are shown in plain words with the address of the user",async({page})=>{
  await server(page);
  await open(page);
  const settings=page.getByTestId("mail-connection");
  await expect(settings).toContainText("anna@example.test");
  await expect(settings).toContainText("imap.platform.test");
  await expect(settings).toContainText("Port 993, encryption SSL/TLS");
  await expect(settings).toContainText("smtp.platform.test");
  await expect(settings).toContainText("Port 465, encryption SSL/TLS (or port 587 with STARTTLS)");
  await expect(settings).toContainText("Password: an app password, not any other password.");
});

test("a new app password is shown once and listed without it",async({page})=>{
  const posts=await server(page,{passwords:[entry()]});
  await open(page);
  await expect(page.getByText("Phone",{exact:true})).toBeVisible();
  await expect(page.getByText(/Last used: .* \(receiving\)/)).toBeVisible();
  await expect(button(page,"Create app password")).toBeDisabled();
  await page.getByLabel("Name of the device or program",{exact:true}).fill("Laptop");
  await button(page,"Send mail ✓").click();
  await button(page,"90 days").click();
  // Said before the password exists (OQ-031).
  await expect(page.getByTestId("app-password-notice")).toHaveText(
    "Anna Rossi will be told: a message about this app password is put in their mailbox. Whoever holds the password can read their mail and send as them.");
  await button(page,"Create app password").click();
  await expect(page.getByRole("alert")).toContainText("It is shown only this time.");
  await expect(page.getByText(secret,{exact:true})).toBeVisible();
  await button(page,"I have copied it").click();
  await expect(page.getByText(secret,{exact:true})).toHaveCount(0);
  await expect(page.getByText("Laptop",{exact:true})).toBeVisible();
  await expect(page.getByText("Never used",{exact:true})).toBeVisible();
  expect(posts).toEqual([{path:`users/${annaId}/app-passwords`,body:{name:"Laptop",scopes:["imap"],expiresInDays:90}}]);
});

test("revoking asks for confirmation",async({page})=>{
  const posts=await server(page,{passwords:[entry()]});
  await open(page);
  await button(page,"Revoke Phone").click();
  await expect(page.getByText("The user is told in their mailbox.",{exact:true})).toBeVisible();
  await button(page,"Confirm revocation").click();
  await expect(page.getByText("Revoked",{exact:true})).toBeVisible();
  expect(posts).toEqual([{path:`app-passwords/${phoneId}/revoke`,body:{}}]);
});

test("a full list, a missing mailbox and servers that are not set up are explained, in Italian too",async({page})=>{
  await server(page,{boxes:[],connection:{imap:null,submission:null},refuse:{status:409,code:"limit_reached"}});
  await open(page);
  const settings=page.getByTestId("mail-connection");
  await expect(settings).toContainText("This user has no personal mailbox yet");
  await expect(settings).toContainText("The platform operator has not switched on access from mail programs yet.");
  // Without a mailbox of their own the user could not be told, so nothing can be created.
  await page.getByLabel("Name of the device or program",{exact:true}).fill("Tablet");
  await expect(button(page,"Create app password")).toBeDisabled();
  await button(page,"Italiano").click();
  await expect(page.getByText("Password per le app",{exact:true})).toBeVisible();
  await expect(button(page,"Crea password per l’app")).toBeVisible();
  await expect(button(page,"Torna agli utenti")).toBeVisible();
});

for(const [code,english,italian] of [
  ["mail_notice_unavailable","The user cannot be told about a new app password: message storage is not available. No password was created.",
    "Non è possibile avvisare l’utente della nuova password per le app: l’archivio dei messaggi non è disponibile. Nessuna password è stata creata."],
  ["mail_user_without_mailbox","This user has no personal mailbox to be told in. Create one under Mailboxes first.",
    "Questo utente non ha una casella personale in cui essere avvisato. Creala prima in Caselle."]] as const){
  test(`a refused app password explains ${code} in both languages`,async({page})=>{
    await server(page,{refuse:{status:409,code}});
    await open(page);
    await page.getByLabel("Name of the device or program",{exact:true}).fill("Tablet");
    await button(page,"Create app password").click();
    await expect(page.getByRole("alert")).toContainText(english);
    await button(page,"Italiano").click();
    await expect(page.getByRole("alert")).toContainText(italian);
    await expect(page.getByTestId("app-password-notice")).toContainText("Anna Rossi riceverà un avviso");
  });
}
