import {expect,test,type Page} from "@playwright/test";
import {execFileSync} from "node:child_process";
import {info,platformSession,relayPassword,state,verifyDkim} from "./stack";
import {button,field,setUpSending,watch} from "./support";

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
  await button(page,"Load platform relay").click();
  await fillRelay(page,"mailpit","1025");
  await button(page,"Save platform relay").click();
  await expect(page.getByText("Platform relay saved.",{exact:true})).toBeVisible();
  await expect(field(page,"Relay password")).toHaveValue("");
  await button(page,"Test platform relay").click();
  await expect(page.getByText("Connection succeeded.",{exact:true})).toBeVisible();

  await button(page,"Delivery section").click();
  await button(page,"Load delivery settings").click();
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

  const list=await (await request.get(mailbox+"messages",{headers:authorization})).json() as {messages:Captured[]};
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
  expect(seen.problems).toEqual([]);
  expect(seen.refused.map(x=>x.replace(/domains\/[0-9a-f-]{36}/,"domains/{id}")))
    .toEqual(["422 POST /api/admin/email/domains/{id}/verify","400 POST /api/admin/email/transport"]);
});
