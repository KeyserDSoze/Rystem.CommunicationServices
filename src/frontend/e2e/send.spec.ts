import {expect,test,type Page} from "@playwright/test";
import {execFileSync} from "node:child_process";
import {info,platformSession,relayPassword,state,verifyDkim} from "./stack";
import {button,copied,field,setUpSending,watch} from "./support";

test.use({storageState:platformSession});

interface Captured {ID:string;Subject:string;From:{Name:string;Address:string};To:{Address:string}[]}
const mailbox="http://127.0.0.1:"+info.mailPort+"/api/v1/";
const authorization={Authorization:"Basic "+Buffer.from("rystem:"+info.mailPassword).toString("base64")};

async function fillRelay(page:Page,host:string,port:string){
  await field(page,"Relay host").fill(host);
  await field(page,"Relay port").fill(port);
  await field(page,"Relay username").fill("rystem");
  await field(page,"Relay password").fill(relayPassword());
}

// A shell with curl and the run's authority: the portal's example must work as copied.
const shell=(command:string,key:string)=>execFileSync("bash",["-c",command],{encoding:"utf8",
  env:{...process.env,CURL_CA_BUNDLE:state+"/tls/ca.crt",RYSTEM_KEY:key,NO_PROXY:"*"}});

test("the platform organization reaches ready by sending the portal's example request",async({page,request})=>{
  // Includes one real retry of a test message, a minute after its first attempt.
  test.setTimeout(360000);
  const seen=await watch(page);
  await page.goto("/");
  await expect(page.getByTestId("sending-state")).toContainText("Sending: blocked");
  const {domain,sender,senderId,key}=await setUpSending(page,"rystem-e2e-platform.org","Rystem platform");

  // Nothing is accepted until a delivery method is chosen.
  await button(page,"Overview section").click();
  await expect(page.getByTestId("sending-state")).toContainText("Sending: blocked");
  await expect(page.getByTestId("step-transport")).toContainText("Current step");

  // The platform relay saved in the portal replaces the deployment's one; here it is the capture server.
  await button(page,"Platform delivery section").click();
  await fillRelay(page,"mailpit","1025");
  await button(page,"Save platform relay").click();
  await expect(page.getByText("Platform relay saved.",{exact:true})).toBeVisible();
  await expect(field(page,"Relay password")).toHaveValue("");
  await button(page,"Test platform relay").click();
  await expect(page.getByText("Connection succeeded.",{exact:true})).toBeVisible();

  await button(page,"Delivery section").click();
  // An organization's own relay may not point inside the deployment.
  await button(page,"Own SMTP relay").click();
  await fillRelay(page,"127.0.0.1","587");
  await button(page,"Save delivery settings").click();
  await expect(page.getByRole("alert").filter({hasText:"The relay address is not allowed."})).toBeVisible();
  await button(page,"Platform relay").click();
  await button(page,"Save delivery settings").click();
  await expect(page.getByText("Delivery settings saved.",{exact:true})).toBeVisible();

  await button(page,"Overview section").click();
  await expect(page.getByTestId("sending-state")).toContainText("Sending: needs attention");
  await expect(page.getByTestId("step-test")).toContainText("Current step");
  await page.getByRole("button",{name:"Copy Example request",exact:true}).click();
  const example=await page.evaluate(()=>navigator.clipboard.readText());
  expect(example).toContain(`https://${info.host}:${info.apiPort}/api/email/messages`);
  expect(example).toContain(senderId);
  expect(example).toContain("YOUR_API_KEY");

  const command=example.replace("-H 'Authorization: Bearer YOUR_API_KEY'",'-H "Authorization: Bearer $RYSTEM_KEY"')
    .replace("curl ","curl --silent --show-error --write-out '\\n%{http_code}' ");
  const [body,status]=shell(command,key).split("\n");
  expect(status).toBe("202");
  const message=JSON.parse(body) as {messageId:string};

  const read=`curl --silent --show-error --write-out '\\n%{http_code}' -H "Authorization: Bearer $RYSTEM_KEY" https://${info.host}:${info.apiPort}/api/email/messages/`+message.messageId;
  // The public API admits 30 requests a minute from one client: poll well inside that.
  await expect.poll(()=>{
    const [answer,code]=shell(read,key).split("\n");
    return code==="200"?(JSON.parse(answer) as {state:string}).state:"HTTP "+code;
  },{timeout:60000,intervals:[1000,2000,3000,5000]}).toBe("accepted_by_transport");

  // Other journeys leave their mail in the same capture: only this sender's is counted.
  const fromHere=async()=>({messages:(await (await request.get(mailbox+"messages",{headers:authorization})).json() as {messages:Captured[]})
    .messages.filter(x=>x.From.Address===sender)});
  const list=await fromHere();
  expect(list.messages).toHaveLength(1);
  const [captured]=list.messages;
  expect(captured.From).toEqual({Name:"Rystem platform",Address:sender});
  expect(captured.To.map(x=>x.Address)).toEqual(["recipient@example.org"]);
  const wire=await (await request.get(mailbox+"message/"+captured.ID+"/raw",{headers:authorization})).text();
  expect(wire).toMatch(new RegExp("DKIM-Signature:[\\s\\S]*d="+domain.replaceAll(".","\\.")));
  const signature=verifyDkim(wire);
  expect(signature.verified).toBe(true);
  expect(signature.record).toMatch(new RegExp("^s[0-9a-f]{32}\\._domainkey\\."+domain.replaceAll(".","\\.")+"$"));

  await button(page,"Overview section").click();
  await button(page,"Check again").click();
  await expect(page.getByTestId("sending-state")).toContainText("Sending: ready");
  await expect(page.getByTestId("step-test")).toContainText("Done");

  // 002-US-06: the API message is listed with its recipient, and a test sent from the portal takes the same path.
  await button(page,"Messages section").click();
  const listed=page.getByTestId("message-"+message.messageId);
  await expect(listed).toContainText("Accepted by the mail relay");
  await expect(listed).toContainText("recipient@example.org — Accepted by the relay");
  const form=page.getByTestId("test-form"),followed=page.getByTestId("test-status");
  await field(page,"Send to").fill("owner@example.org");
  await form.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(followed).toContainText("Accepted by the mail relay",{timeout:60000});
  await expect(followed).toContainText("This does not yet prove that it reached the mailbox.");
  const after=await fromHere();
  expect(after.messages).toHaveLength(2);
  const sent=after.messages.find(x=>x.To[0].Address==="owner@example.org")!;
  expect(sent.Subject).toBe("Test message from your email portal");
  expect(sent.From).toEqual({Name:"Rystem platform",Address:sender});
  expect(verifyDkim(await (await request.get(mailbox+"message/"+sent.ID+"/raw",{headers:authorization})).text()).verified).toBe(true);

  // A relay that refuses the password: said in plain words, and the same test leaves once it is repaired.
  const savePlatformRelay=async(password:string)=>{
    await button(page,"Platform delivery section").click();
    await field(page,"Relay password").fill(password);
    await button(page,"Save platform relay").click();
    await expect(page.getByText("Platform relay saved.",{exact:true})).toBeVisible();
    await button(page,"Messages section").click();
  };
  await savePlatformRelay("wrong-synthetic-password");
  await field(page,"Send to").fill("repaired@example.org");
  await form.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(followed).toContainText("The mail relay refused the user name or password.",{timeout:60000});
  await expect(followed).toContainText("Waiting to try again");
  await savePlatformRelay(relayPassword());
  // The screen follows the waiting test again, and its retry is accepted without reloading.
  await expect(followed).toContainText("Accepted by the mail relay",{timeout:180000});
  await expect(followed).toContainText("repaired@example.org");
  const repaired=await fromHere();
  expect(repaired.messages.filter(x=>x.To[0].Address==="repaired@example.org")).toHaveLength(1);

  // 011-US-01 and US-04: write a template, preview it, publish it, send it from an application and as a test.
  await button(page,"Templates section").click();
  await field(page,"Template name").fill("Order confirmation");
  await button(page,"Create template").click();
  await field(page,"Subject").fill("Order {{number}} confirmed");
  await field(page,"HTML").fill('<p>Hello {{customer.name}},</p><p><a href="{{link}}">See order {{number}}</a></p>');
  await button(page,"Save draft").click();
  await expect(page.getByText("Draft saved.",{exact:true})).toBeVisible();
  await field(page,"customer.name").fill("Ada");
  await field(page,"number").fill("A-7");
  await field(page,"link").fill("https://shop.example.test/orders/7");
  await button(page,"Save and preview").click();
  await expect(page.getByTestId("template-preview")).toContainText("Order A-7 confirmed");
  await expect(page.frameLocator('iframe[title="HTML preview"]').locator("p").first()).toHaveText("Hello Ada,");
  await button(page,"Publish").click();
  await expect(page.getByTestId("version-1")).toContainText("Published · In use");

  const templatedCommand=(await copied(page,"Request for your application")).replace("-H 'Authorization: Bearer YOUR_API_KEY'",'-H "Authorization: Bearer $RYSTEM_KEY"')
    .replace("curl ","curl --silent --show-error --write-out '\\n%{http_code}' ");
  const [answered,answer]=shell(templatedCommand,key).split("\n");
  expect(answer).toBe("202");
  const templated=JSON.parse(answered) as {messageId:string};
  await field(page,"Send to").fill("templates@example.org");
  await page.getByTestId("template-test").getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(page.getByTestId("template-test-status")).toContainText("Accepted by the mail relay",{timeout:60000});

  const delivered=async()=>(await fromHere()).messages.filter(x=>x.Subject==="Order A-7 confirmed");
  await expect.poll(async()=>(await delivered()).map(x=>x.To[0].Address).sort(),{timeout:60000})
    .toEqual(["recipient@example.org","templates@example.org"]);
  for(const x of await delivered()){
    const raw=await (await request.get(mailbox+"message/"+x.ID+"/raw",{headers:authorization})).text();
    expect(raw).toContain("multipart/alternative");
    expect(x.From).toEqual({Name:"Rystem platform",Address:sender});
    expect(verifyDkim(raw).verified).toBe(true);
  }
  await button(page,"Messages section").click();
  await expect(page.getByTestId("message-"+templated.messageId)).toContainText("Accepted by the mail relay");

  // 002-US-05 and 003-US-04: a message with a hosted unsubscribe link, the one click of a mail provider, and
  // what the events say about the message, through the public edge and in the portal.
  await button(page,"Platform delivery section").click();
  await field(page,"Public address of this platform").fill(`https://${info.host}:${info.apiPort}`);
  await button(page,"Save public address").click();
  await expect(page.getByText("Public address saved.",{exact:true})).toBeVisible();

  const submit=(idempotency:string)=>shell(`curl --silent --show-error --write-out '\\n%{http_code}' -H "Authorization: Bearer $RYSTEM_KEY" `+
    `-H 'Idempotency-Key: ${idempotency}' -H 'Content-Type: application/json' -d '${JSON.stringify({senderId,from:sender,
      recipients:["leaver@example.org"],subject:"Newsletter",textBody:"News",unsubscribe:{mode:"hosted"}})}' `+
    `https://${info.host}:${info.apiPort}/api/email/messages`,key).split("\n");
  const [accepted,acceptedStatus]=submit("unsubscribe-1");
  expect(acceptedStatus).toBe("202");
  const news=(JSON.parse(accepted) as {messageId:string}).messageId;
  const toLeaver=async()=>(await fromHere()).messages.filter(x=>x.To[0].Address==="leaver@example.org");
  await expect.poll(async()=>(await toLeaver()).length,{timeout:60000}).toBe(1);
  const wire2=(await (await request.get(mailbox+"message/"+(await toLeaver())[0].ID+"/raw",{headers:authorization})).text())
    .replace(/\r?\n[ \t]+/g," ");
  expect(wire2).toMatch(/^List-Unsubscribe-Post: List-Unsubscribe=One-Click\s*$/m);
  const link=/^List-Unsubscribe: <([^>]+)>/m.exec(wire2)![1];
  expect(link.startsWith(`https://${info.host}:${info.apiPort}/api/email/unsubscribe/`)).toBe(true);
  expect(wire2.toLowerCase()).toMatch(/dkim-signature:[^\n]*list-unsubscribe-post/);

  const curl="curl --silent --show-error --output /dev/null --write-out '%{http_code}' ";
  expect(shell(curl+`'${link}'`,key)).toBe("200");
  expect(shell(curl+`--data 'List-Unsubscribe=One-Click' '${link}'`,key)).toBe("200");
  const [refusal,refusedStatus]=submit("unsubscribe-2");
  expect([refusedStatus,JSON.parse(refusal)]).toEqual(["409",{code:"recipient_unsubscribed"}]);

  const events=()=>{
    const [answer,code]=shell(`curl --silent --show-error --write-out '\\n%{http_code}' -H "Authorization: Bearer $RYSTEM_KEY" `+
      `'https://${info.host}:${info.apiPort}/api/email/messages/${news}/events?after=0&limit=10'`,key).split("\n");
    expect(code).toBe("200");
    return (JSON.parse(answer) as {events:{type:string}[]}).events.map(x=>x.type);
  };
  await expect.poll(events,{timeout:30000,intervals:[2000,3000,5000]}).toEqual(["email.accepted","email.relayed"]);

  await button(page,"Suppressions section").click();
  await expect(page.getByTestId("unsubscribed")).toContainText("leaver@example.org");
  await button(page,"Messages section").click();
  const newsletter=page.getByTestId("message-"+news);
  await newsletter.getByRole("button",{name:"Details",exact:true}).click();
  const timeline=newsletter.getByTestId("timeline").getByRole("listitem");
  await expect(timeline).toHaveCount(2);
  await expect(timeline.first()).toContainText("Taken in charge");
  await expect(timeline.last()).toContainText("Accepted by the relay — leaver@example.org");
  expect(seen.problems).toEqual([]);
  expect(seen.refused.map(x=>x.replace(/domains\/[0-9a-f-]{36}/,"domains/{id}")))
    .toEqual(["422 POST /api/admin/email/domains/{id}/verify","400 POST /api/admin/email/transport"]);
});
