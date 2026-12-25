import {expect,test,type Locator,type Page} from "@playwright/test";
import {bounceBack,info,platformSession,publish,verifyDkim} from "./stack";
import {button,copied,field,watch} from "./support";

test.use({storageState:platformSession});

interface Captured {ID:string;To:{Address:string}[]}
const authorization={Authorization:"Basic "+Buffer.from("rystem:"+info.mailPassword).toString("base64")};
// The delivery host, the receiving server and the bounce listener of deploy/compose.e2e.yml.
const host=info.subnet+".14",receiver=info.subnet+".15",listener=info.subnet+".16";
const recipients="rystem-e2e-receiver.org",mx="mx."+recipients;
const bounce="mx.rystem-e2e-bounce.org",spf="spf.rystem-e2e-bounce.org",ehlo="out.rystem-e2e-bounce.org";
const domain="rystem-e2e-platform.org";

async function copiedIn(page:Page,block:Locator,label:string):Promise<string>{
  await page.evaluate(()=>navigator.clipboard.writeText(""));
  await block.getByRole("button",{name:"Copy "+label,exact:true}).click();
  await expect.poll(()=>page.evaluate(()=>navigator.clipboard.readText())).not.toBe("");
  return page.evaluate(()=>navigator.clipboard.readText());
}

test("the platform delivers directly to a receiving server once the checks and the records are in place",async({page,request})=>{
  test.setTimeout(360000);
  const seen=await watch(page);
  publish(recipients,"10 "+mx,"MX");
  publish(mx,receiver,"A");
  publish(bounce,listener,"A");
  publish(ehlo,host,"A");
  publish(host.split(".").reverse().join(".")+".in-addr.arpa",ehlo,"PTR");
  await page.goto("/");

  // 002-US-03: the platform settings, one sending address and the SPF record the portal asks for.
  await button(page,"Platform delivery section").click();
  const direct=page.getByTestId("direct-delivery");
  await expect(direct).toContainText("Direct delivery is off. Nothing is sent directly.");
  await expect(direct).toContainText("mail-1 ("+host+")");
  await field(page,"Bounce host name").fill(bounce);
  await field(page,"SPF record name for your sending IPs").fill(spf);
  await field(page,"Domains used to test port 25 (comma separated)").fill(recipients);
  await button(page,"Save direct delivery settings").click();
  await expect(direct.getByText("Direct delivery settings saved.",{exact:true})).toBeVisible();
  await button(page,"Add a sending address").click();
  await field(page,"Public IP address").fill(host);
  await field(page,"Local IP address on the delivery host").fill(host);
  await field(page,"Name the server announces (EHLO)").fill(ehlo);
  await button(page,"This public address is fixed (static)").click();
  await button(page,"Save address").click();
  const address=page.getByTestId("direct-address-"+host);
  await expect(address).toBeVisible();
  publish(spf,await copied(page,"Value"));

  await button(page,"Run checks now").click();
  await expect(async()=>{
    await button(page,"Refresh direct delivery").click();
    await expect(address).toContainText("Ready to send",{timeout:2000});
    // The state can show before the checks that led to it: they are read a moment apart.
    await expect(address).toContainText("Email signing (DKIM) works on this host.",{timeout:2000});
  }).toPass({timeout:120000,intervals:[3000]});
  for(const passed of ["A mail server answered on port 25.","Mail leaves from the public address entered.",
    "Reverse DNS matches the announced name.","The address is not on the blocklists checked.","The bounce host accepts delivery reports.",
    "The SPF record allows this address.","Email signing (DKIM) works on this host."])
    await expect(address).toContainText(passed);
  await button(page,"Enable direct delivery").click();
  await expect(direct).toContainText("Direct delivery is on. Organizations you allow can choose it.");

  const organization=page.getByTestId("organization-Default");
  await organization.getByRole("button",{name:"Delivery options",exact:true}).click();
  await organization.getByRole("button",{name:"Allow direct delivery",exact:true}).click();
  await organization.getByRole("button",{name:"Save delivery options",exact:true}).click();
  await expect(organization.getByText("Delivery options saved.",{exact:true})).toBeVisible();

  // 002-US-02: the organization chooses it and publishes what its sender domain needs.
  await button(page,"Delivery section").click();
  await button(page,"Direct delivery").click();
  await button(page,"Save delivery settings").click();
  await expect(page.getByText("Delivery settings saved.",{exact:true})).toBeVisible();
  const sender=page.getByTestId("readiness-"+domain);
  await expect(sender).toContainText("Not ready");
  for(const id of ["return_mx","spf","dmarc"]){
    const record=sender.getByTestId("record-"+id);
    const name=await copiedIn(page,record,"Full name"),type=await copiedIn(page,record,"Type") as "TXT"|"MX";
    const value=await copiedIn(page,record,"Value");
    publish(name,type==="MX"?await copiedIn(page,record,"Priority")+" "+value:value,type);
  }
  await button(page,"Check now: "+domain).click();
  await expect(sender).toContainText("Ready for direct delivery");

  await button(page,"Messages section").click();
  const form=page.getByTestId("test-form"),followed=page.getByTestId("test-status");
  await field(page,"Send to").fill("owner@"+recipients);
  await form.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(followed).toContainText("Accepted by the recipient's mail server",{timeout:60000});
  await expect(followed).toContainText("Encryption: encrypted, certificate verified");

  const mailbox="http://127.0.0.1:"+info.receiverPort+"/api/v1/";
  const list=await (await request.get(mailbox+"messages",{headers:authorization})).json() as {messages:Captured[]};
  expect(list.messages.map(x=>x.To[0].Address)).toEqual(["owner@"+recipients]);
  const wire=await (await request.get(mailbox+"message/"+list.messages[0].ID+"/raw",{headers:authorization})).text();
  // Aligned return path, the announced name and a signature an independent implementation accepts.
  expect(wire).toMatch(new RegExp("^Return-Path: <b\\+[0-9a-f]{32}@bounce\\."+domain.replaceAll(".","\\.")+">","m"));
  expect(wire).toContain(ehlo);
  expect(wire).toContain(host);
  expect(verifyDkim(wire).verified).toBe(true);

  // 002-US-04, 004-AC-15: a receiving server takes a message and returns it later. Its report goes to the return
  // path through the published records, over STARTTLS, to the platform's own listener.
  const gone="gone@"+recipients;
  await field(page,"Send to").fill(gone);
  await form.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(followed).toContainText(gone);
  await expect(followed).toContainText("Accepted by the recipient's mail server",{timeout:60000});
  const captured=await (await request.get(mailbox+"search?query="+encodeURIComponent("to:"+gone),{headers:authorization})).json() as {messages:Captured[]};
  const returned=bounceBack(await (await request.get(mailbox+"message/"+captured.messages[0].ID+"/raw",{headers:authorization})).text());
  expect(returned).toMatchObject({mx:bounce,tls:expect.stringMatching(/^TLSv1\.[23]$/),reply:250,relayRefused:true});

  await button(page,"Refresh messages").click();
  const row=page.getByTestId(/^message-(?!filters)/).filter({hasText:gone});
  await expect(row).toContainText("Returned as undeliverable");
  await field(page,"Send to").fill(gone);
  await form.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(page.getByTestId("test-refusal")).toContainText("This address is on the suppression list, so nothing is sent to it.");
  await button(page,"Suppressions section").click();
  await expect(page.getByText(gone,{exact:true})).toBeVisible();
  await expect(page.getByText("Hard bounce exclusion").first()).toBeVisible();
  await button(page,"Messages section").click();

  // A recipient domain that does not exist is refused for good, in plain words.
  await field(page,"Send to").fill("nobody@nowhere."+recipients);
  await form.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(followed).toContainText("The recipient domain does not exist. Check the address.",{timeout:60000});
  await expect(followed).toContainText("Not sent");
  expect(seen.problems).toEqual([]);
  // Only the test to the suppressed address was refused, and the page said why.
  expect(seen.refused).toEqual(["409 POST /api/admin/email/messages/test"]);
});
