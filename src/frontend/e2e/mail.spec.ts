import {expect,test,type Page} from "@playwright/test";
import {deliver,info,platformSession,publish,storedContent} from "./stack";
import {button,copied,field,firstAccess,secretValue,watch} from "./support";

const domain="rystem-e2e-mail.org",remote="rystem-e2e-sender.org",mxHost="mx.rystem-e2e-bounce.org";
const card=(page:Page,purpose:string)=>page.getByTestId("dns-record-"+purpose);
const section=(page:Page,name:string)=>button(page,name+" section").click();
const words="e2e-private-words",subject="e2e-private-subject";
const write=(to:string,via?:string)=>deliver({from:"bob@"+remote,to,subject,body:words+"\n",via});

test.use({storageState:platformSession});

// A mailbox created in the portal receives mail through the platform's own listener. No virus scanner runs in
// this stack, so mail is deferred until the organization turns the check off.
test("a mailbox is created, receives mail through the listener and shows counts, never content",async({page,browser})=>{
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
  expect(seen.problems).toEqual([]);
  await own.close();
});
