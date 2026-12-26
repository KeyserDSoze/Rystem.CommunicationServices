import {expect,test,type Page} from "@playwright/test";
import {deliver,info,mailProgram,memberSession,platformSession,publish,storedContent,verifyDkim} from "./stack";
import {button,copied,copiedFrom,field,firstAccess,secretValue,watch} from "./support";

const domain="rystem-e2e-mail.org",remote="rystem-e2e-sender.org",mxHost="mx.rystem-e2e-bounce.org";
const card=(page:Page,purpose:string)=>page.getByTestId("dns-record-"+purpose);
const section=(page:Page,name:string)=>button(page,name+" section").click();
const words="e2e-private-words",subject="e2e-private-subject";
const write=(to:string,via?:string)=>deliver({from:"bob@"+remote,to,subject,body:words+"\n",via});

interface Inbox {signedIn:boolean;folders:string[];messages:{from:string;subject:string;messageId:string;text:string}[]}
interface Sent {signedIn:boolean;plaintextAuth:boolean|null;sender:string|null;recipient:string|null;data:string|null;kept:boolean}
const captured="http://127.0.0.1:"+info.mailPort+"/api/v1/";
const authorization={Authorization:"Basic "+Buffer.from("rystem:"+info.mailPassword).toString("base64")};

test.use({storageState:platformSession});

// A mailbox created in the portal receives mail through the platform's own listener, is read over IMAP and
// answers over authenticated SMTP with an app password made in the portal. No virus scanner runs in this stack,
// so mail is deferred until the organization turns the check off.
test("a mailbox is created, receives mail, and a mail program reads it and replies",async({page,browser,request})=>{
  test.setTimeout(360000);
  await page.goto("/");
  await button(page,"Organizations section").click();
  const temporary=secretValue();
  await field(page,"Organization name").fill("Hooli");
  await field(page,"Initial administrator username").fill("owner");
  await field(page,"Temporary password").fill(temporary);
  await field(page,"Confirm temporary password").fill(temporary);
  await button(page,"Create organization").click();
  const organization=await copied(page,"New organization ID");

  const own=await browser.newContext({storageState:{cookies:[],origins:[]}});
  const member=await own.newPage();
  const seen=await watch(member);
  await firstAccess(member,"owner",temporary,organization);

  await section(member,"Domains");
  await field(member,"Domain name").fill(domain);
  await button(member,"Register domain").click();
  await button(member,"Advanced: "+domain).click();
  publish(await copied(member,"TXT record name"),await copied(member,"TXT record value"));
  await button(member,"Verify DNS").click();
  await expect(member.getByText("Verified · Enabled",{exact:true})).toBeVisible();

  await section(member,"Mailbox users");
  await field(member,"User name").fill("anna");
  await field(member,"Full name").fill("Anna Rossi");
  await button(member,"Add user").click();
  await expect(member.getByText("Anna Rossi",{exact:true})).toBeVisible();

  await section(member,"Mailboxes");
  await expect(button(member,domain+" ✓")).toBeVisible();
  await field(member,"Name before the @").fill("info");
  await field(member,"Display name").fill("Information");
  await button(member,"Shared (a team)").click();
  await button(member,"Create mailbox").click();
  await expect(member.getByText("info@"+domain,{exact:true})).toBeVisible();
  await field(member,"Name before the @").fill("anna");
  await field(member,"Display name").fill("Anna");
  await button(member,"Personal (one person)").click();
  await button(member,"Anna Rossi").click();
  await button(member,"Create mailbox").click();
  await expect(member.getByText("anna@"+domain,{exact:true})).toBeVisible();
  await button(member,"Open info@"+domain).click();
  await member.locator('[data-testid^="access-"]').getByRole("button",{name:"Read",exact:true}).click();
  await expect(member.getByText("Saved.",{exact:true})).toBeVisible();

  await section(member,"Aliases");
  await field(member,"Name before the @").fill("sales");
  await button(member,"info@"+domain).click();
  await button(member,"Create alias").click();
  await expect(member.getByText("sales@"+domain,{exact:true})).toBeVisible();

  await section(member,"Receiving domains");
  await button(member,"info@"+domain).click();
  await button(member,"Turn on receiving").click();
  await expect(member.getByText("Waiting for the MX record",{exact:true})).toBeVisible();
  // Nothing is received before the MX record points here.
  await button(member,"Check the MX record").click();
  await expect(member.getByRole("alert")).toContainText("The MX record does not point only to this platform yet.");
  publish(domain,"10 "+await copied(member,"Mail server"),"MX");
  publish(mxHost,info.subnet+".16","A");
  await button(member,"Check the MX record").click();
  await expect(member.getByText("Receiving",{exact:true})).toBeVisible();

  await section(member,"Domains");
  await button(member,"Set up domain").click();
  await expect(card(member,"inbound")).toContainText("Published");

  // The sender's domain authorizes its server and asks to reject what fails.
  publish(remote,"v=spf1 ip4:"+info.subnet+".17 -all");
  publish("_dmarc."+remote,"v=DMARC1; p=reject");
  publish(info.subnet.split(".").reverse().join(".").replace(/^/,"17.")+".in-addr.arpa","mx."+remote,"PTR");

  const deferred=write("info@"+domain);
  expect(deferred).toMatchObject({mx:mxHost,recipient:expect.stringMatching(/^250 2\.1\.5 /),data:expect.stringMatching(/^451 4\.7\.1 /)});
  expect(storedContent(words)).toEqual({objects:0,readable:false});

  await section(member,"Receiving settings");
  await button(member,"Not required").click();
  await button(member,"Save receiving settings").click();
  await expect(member.getByText("Receiving settings saved.",{exact:true})).toBeVisible();

  expect(write("info@"+domain).data).toMatch(/^250 2\.0\.0 /);
  expect(write("sales@"+domain).data).toMatch(/^250 2\.0\.0 /);
  expect(write("nobody@"+domain).recipient).toMatch(/^550 5\.1\.1 /);
  expect(write("someone@rystem-e2e-elsewhere.org",domain).recipient).toMatch(/^550 5\.7\.1 /);
  // Kept encrypted: the words are in no stored object.
  expect(storedContent(words)).toEqual({objects:2,readable:false});

  await section(member,"Mailboxes");
  await expect(member.getByText(/^Messages: 2 · Space used: /)).toBeVisible();
  await button(member,"Open info@"+domain).click();
  await expect(member.getByText("Inbox: 2 (2 unread)",{exact:true})).toBeVisible();
  await expect(member.getByText(/Inbox · SPF pass · DKIM none · DMARC pass · Not checked for viruses/)).toHaveCount(2);
  const shown=await member.locator("body").innerText();
  for(const secret of [subject,words,"bob@",remote])expect(shown).not.toContain(secret);

  // 009: the user's mail program gets its settings and its own password from the portal.
  const address="anna@"+domain;
  const programs=async()=>{
    await section(member,"Mailbox users");
    await button(member,"Mail programs and app passwords").click();
  };
  await programs();
  const settings=member.getByTestId("mail-connection");
  for(const value of [address,"imap.rystem-e2e-bounce.org","smtp.rystem-e2e-bounce.org"])await expect(settings).toContainText(value);
  await field(member,"Name of the device or program").fill("Thunderbird");
  await button(member,"Create app password").click();
  const password=await copied(member,"App password");
  await button(member,"I have copied it").click();
  await expect(member.getByText(password,{exact:true})).toHaveCount(0);

  expect(write(address).data).toMatch(/^250 2\.0\.0 /);
  const read=(secret=password)=>mailProgram<Inbox>({action:"read",user:address,password:secret});
  expect(read(password.slice(0,-1)+(password.endsWith("a")?"b":"a"))).toEqual({signedIn:false});
  const inbox=read();
  expect(inbox.signedIn).toBe(true);
  expect(inbox.folders).toEqual(expect.arrayContaining(["INBOX","Drafts","Sent","Trash","Junk"]));
  // The shared mailbox the user was given access to.
  expect(inbox.folders.filter(x=>x.startsWith("Shared/info@"+domain))).not.toEqual([]);
  expect(inbox.messages).toHaveLength(2);
  // OQ-031: the user is told that an administrator made a password for them; the notice never holds it.
  const notice=inbox.messages.find(x=>x.from.includes("postmaster@"+domain))!;
  expect(notice.subject).toContain("New app password");
  expect(notice.text).toContain('Name: "Thunderbird"');
  expect(notice.text).not.toContain(password);
  const received=inbox.messages.find(x=>x.from==="bob@"+remote)!;
  expect(received).toMatchObject({from:"bob@"+remote,subject,text:expect.stringContaining(words)});

  const answer=(from:string,security:"tls"|"starttls")=>mailProgram<Sent>({action:"send",user:address,password,security,from,
    to:received.from,subject:"Re: "+received.subject,body:"e2e-answer\n",inReplyTo:received.messageId});
  // Nothing is sent from an address before the organization has set it up as a sender.
  expect(answer(address,"tls")).toMatchObject({signedIn:true,sender:expect.stringMatching(/^553 5\.7\.1 /),data:null});

  await section(member,"Delivery");
  await button(member,"Platform relay").click();
  await button(member,"Save delivery settings").click();
  await expect(member.getByText("Delivery settings saved.",{exact:true})).toBeVisible();
  await section(member,"Domains");
  await button(member,"Set up domain").click();
  await button(member,"Create DKIM key").click();
  await expect(card(member,"dkim")).toBeVisible();
  publish(await copiedFrom(member,"dkim","Full name"),await copiedFrom(member,"dkim","Value"));
  await button(member,"Check again").click();
  await expect(card(member,"dkim")).toContainText("Published");
  await button(member,"Turn on DKIM signing").click();
  await expect(member.getByTestId("setup-step-activate")).toContainText("Done");
  await button(member,"Open Senders").click();
  await button(member,domain).click();
  await field(member,"Sender address").fill(address);
  await button(member,"Create sender").click();
  await expect(member.getByText(address,{exact:true})).toBeVisible();

  const reply=answer(address,"starttls");
  expect(reply).toMatchObject({signedIn:true,plaintextAuth:false,sender:expect.stringMatching(/^250 /),
    recipient:expect.stringMatching(/^250 /),data:expect.stringMatching(/^250 /),kept:true});
  // Reading a shared mailbox does not allow writing as it.
  expect(answer("info@"+domain,"tls")).toMatchObject({sender:expect.stringMatching(/^553 5\.7\.1 /),data:null});

  const arrived=async()=>(await (await request.get(captured+"messages",{headers:authorization})).json() as
    {messages:{ID:string;Subject:string;From:{Address:string};To:{Address:string}[]}[]}).messages
    .filter(x=>x.From.Address===address);
  await expect.poll(async()=>(await arrived()).length,{timeout:60000}).toBe(1);
  const [delivered]=await arrived();
  expect(delivered.To.map(x=>x.Address)).toEqual(["bob@"+remote]);
  expect(delivered.Subject).toBe("Re: "+subject);
  const wire=await (await request.get(captured+"message/"+delivered.ID+"/raw",{headers:authorization})).text();
  expect(wire).toContain("e2e-answer");
  expect(verifyDkim(wire).verified).toBe(true);

  // A revoked password stops working at once.
  await programs();
  await button(member,"Revoke Thunderbird").click();
  await button(member,"Confirm revocation").click();
  await expect(member.getByText("Revoked",{exact:true})).toBeVisible();
  expect(read()).toEqual({signedIn:false});
  expect(seen.problems).toEqual([]);
  // The test of the mail settings page continues with this organization.
  await own.storageState({path:memberSession});
  await own.close();
});
