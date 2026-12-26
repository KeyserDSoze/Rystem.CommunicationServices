import {expect,test,type Page} from "@playwright/test";
import {identityIssuer,info,mailProgram,memberSession,publish,userOrigin} from "./stack";
import {button,copied,field,watch} from "./support";

const domain="rystem-e2e-mail.org",address="anna@"+domain;
const section=(page:Page,name:string)=>button(page,name+" section").click();
const portal=`https://${info.host}:${info.adminPort}`;

test.use({storageState:memberSession});

// 009: the organization's administrator publishes sign-in for its mail users; a user sets up a mail program from
// the settings page, which is served apart from the portal, with a one-time code and with the organization's
// identity provider (a synthetic one), and a mail program signs in with that provider's token.
test("a mail user sets up a mail program without the administrator's portal",async({page,browser,playwright})=>{
  test.setTimeout(300000);
  const seen=await watch(page);
  await page.goto("/");
  await section(page,"Mailbox users");
  await button(page,"Sign-in with your organization").click();
  await expect(page.getByText(userOrigin+"/api/user/oidc/callback",{exact:true})).toBeVisible();
  await field(page,"Name shown to users").fill("Stack ID");
  await field(page,"Issuer address (https)").fill(identityIssuer);
  await field(page,"Client ID of the settings page").fill("mail-settings");
  await field(page,"Accepted audiences of mail program tokens").fill("api://mail");
  await field(page,"Required scope (optional)").fill("mail.access");
  await button(page,"Add identity provider").click();
  await button(page,"Check Stack ID").click();
  await expect(page.getByText("The provider answers.",{exact:true})).toBeVisible();

  // The domain setup names the servers for mail programs, and a real lookup finds what is published.
  await section(page,"Domains");
  await button(page,"Set up domain").click();
  const service=page.getByTestId("dns-record-client_discovery").filter({hasText:"_imaps"});
  await expect(service).toContainText("Mail program setup (_imaps)");
  publish("_imaps._tcp."+domain,"0 1 993 imap.rystem-e2e-bounce.org","SRV");
  await button(page,"Check again").click();
  await expect(service).toContainText("Published");
  await section(page,"Mailbox users");
  await button(page,"Sign-in of Anna Rossi").click();
  await button(page,"Create one-time code").click();
  const code=await copied(page,"One-time code");
  expect(await copied(page,"Page address")).toBe(userOrigin+"/user");
  await button(page,"I have copied it").click();

  const own=await browser.newContext({storageState:{cookies:[],origins:[]},baseURL:userOrigin,
    permissions:["clipboard-read","clipboard-write"]});
  const user=await own.newPage();
  const userSeen=await watch(user);
  await user.goto("/");
  await expect(user).toHaveURL(userOrigin+"/user");
  const start=async()=>{
    await field(user,"Your email address").fill(address);
    await button(user,"Continue").click();
  };
  const redeem=async()=>{
    await field(user,"One-time code").fill(code);
    await button(user,"Sign in with the code").click();
  };
  await start();
  await redeem();
  await expect(user.getByText("Signed in as "+address,{exact:true})).toBeVisible();
  const settings=user.getByTestId("mail-connection");
  for(const value of [address,"imap.rystem-e2e-bounce.org","smtp.rystem-e2e-bounce.org"])await expect(settings).toContainText(value);
  await field(user,"Name of the device or program").fill("Phone");
  await button(user,"Create app password").click();
  const password=await copied(user,"App password");
  await button(user,"I have copied it").click();
  expect(mailProgram({action:"signin",user:address,password})).toEqual({imap:true,smtp:true});
  await button(user,"Revoke Phone").click();
  await button(user,"Confirm revocation").click();
  // The mail journey already revoked one password of this user: wait for the second.
  await expect(user.getByText("Revoked",{exact:true})).toHaveCount(2);
  expect(mailProgram({action:"signin",user:address,password})).toEqual({imap:false,smtp:false});
  await button(user,"Sign out").click();

  // A code works once.
  await start();
  await redeem();
  await expect(user.getByRole("alert")).toContainText("The code or the address is not right");

  // The provider knows the person, the platform not yet: the identifier is shown, and nothing else happens.
  const atProvider=async()=>{
    await button(user,"Sign in with Stack ID").click();
    await expect(user.getByRole("heading",{name:"Stack identity provider"})).toBeVisible();
    await field(user,"Account").fill("stack-anna");
    await field(user,"Email address").fill(address);
    await button(user,"Sign in").click();
  };
  await user.goto("/user");
  await start();
  await atProvider();
  await expect(user.getByRole("alert")).toContainText("is not linked to a mailbox yet");
  const subject=await copied(user,"Identifier");
  expect(subject).toBe("stack-anna");

  const provider=await playwright.request.newContext({ignoreHTTPSErrors:true});
  const token=await (await provider.get(`https://127.0.0.1:${info.idpPort}/mail-token?subject=${subject}`)).text();
  const withToken=()=>mailProgram({action:"signin",user:address,token});
  expect(withToken()).toEqual({imap:false,smtp:false});

  await button(page,"Stack ID").click();
  await field(page,"Subject identifier at the provider").fill(subject);
  await button(page,"Link identity").click();
  await expect(page.getByText(subject,{exact:true})).toBeVisible();

  await start();
  await atProvider();
  await expect(user.getByText("Signed in as "+address,{exact:true})).toBeVisible();
  expect(withToken()).toEqual({imap:true,smtp:true});

  // Removing the link ends what it gave: the session and the mail programs' token.
  await button(page,"Unlink "+subject).click();
  await button(page,"Confirm unlink").click();
  await expect(page.getByText("No linked identity.",{exact:true})).toBeVisible();
  expect(withToken()).toEqual({imap:false,smtp:false});
  await user.reload();
  await expect(field(user,"Your email address")).toBeVisible();

  // Nothing of the administration is served where users are, and nothing of theirs where administrators are.
  const status=(on:Page,path:string)=>on.evaluate(async path=>(await fetch(path)).status,path);
  for(const path of ["/api/admin/auth/csrf","/api/admin/mail/users","/api/email/openapi.json"])
    expect(await status(user,path),path).toBe(404);
  expect(await status(page,"/api/user/session")).toBe(404);
  const automatic=await user.evaluate(async path=>(await fetch(path)).text(),"/mail/config-v1.1.xml?emailaddress="+encodeURIComponent(address));
  expect(automatic).toContain("imap.rystem-e2e-bounce.org");

  expect(seen.problems).toEqual([]);
  expect(userSeen.problems).toEqual([]);
  await provider.dispose();
  await own.close();
});
