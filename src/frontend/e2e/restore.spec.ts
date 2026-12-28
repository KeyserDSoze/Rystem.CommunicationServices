import {expect,test} from "@playwright/test";
import {randomBytes} from "node:crypto";
import {info,onStack,platformSession,verifyDkim} from "./stack";
import {button,callApi,copied,field,firstAccess,secretValue,setUpSending,staged} from "./support";

// 001 T096: the order of docs/backup-recovery.md, rehearsed with synthetic data: database, then stored content, with the
// same keys. The stack's database and content volume are destroyed in between.
test.use({storageState:platformSession});

const mailbox="http://127.0.0.1:"+info.mailPort+"/api/v1/";
const authorization={Authorization:"Basic "+Buffer.from("rystem:"+info.mailPassword).toString("base64")};
// Every service that writes to the database or the content.
const writers=["application","delivery","webhooks","mx","imap","submission"];
const psql=(sql:string)=>onStack(["exec","-T","postgres","psql","-U","postgres","-d","postgres","-v","ON_ERROR_STOP=1","-Atc",sql]);
const content=(command:string,...args:string[])=>(input?:Buffer)=>
  onStack(["run","--rm","-T","--no-deps","--user","1654:1654","--entrypoint",command,"state-init",...args],input);

test("a queued message with a file survives the loss and restore of the database and the stored content",async({page,browser,request})=>{
  test.setTimeout(600000);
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
  await firstAccess(member,"owner",temporary,organization);
  const application=await setUpSending(member,"rystem-e2e-hooli.org","Hooli");
  await button(member,"Delivery section").click();
  await button(member,"Platform relay").click();
  await button(member,"Save delivery settings").click();
  await expect(member.getByText("Delivery settings saved.",{exact:true})).toBeVisible();

  const report=randomBytes(1024*1024);
  const status=()=>{
    const [code,answer]=callApi(application,"messages/"+message);
    return code==="200"?JSON.parse(answer) as {state:string;recipients:{state:string}[]}:{state:"HTTP "+code,recipients:[]};
  };
  let message="";
  // The relay does not answer: the message stays in the queue.
  onStack(["pause","mailpit"]);
  try{
    const [code,answer]=callApi(application,"messages","-H","Idempotency-Key: restore-1","-H","Content-Type: application/json",
      "--data-binary",JSON.stringify({senderId:application.senderId,from:application.sender,recipients:["restored@example.org"],
        subject:"After the restore",textBody:"The file is attached.",
        attachments:[{uploadId:staged(application,"ledger.bin",report)}]}));
    expect(code,answer).toBe("202");
    message=(JSON.parse(answer) as {messageId:string}).messageId;
    await expect.poll(()=>status().recipients[0]?.state,{timeout:150000,intervals:[5000]}).toBe("deferred");
    onStack(["stop",...writers]);

    // Back up the database first, then the content; destroy both; restore in the same order.
    const database=onStack(["exec","-T","postgres","pg_dump","-U","postgres","-Fc","--create","rystem"]);
    const objects=content("tar","-C","/content","-cf","-","content")();
    psql("DROP DATABASE rystem WITH (FORCE)");
    content("find","/content","-mindepth","1","-delete")();
    expect(psql("SELECT count(*) FROM pg_database WHERE datname='rystem'").toString().trim()).toBe("0");
    expect(content("find","/content","-type","f")().toString().trim()).toBe("");
    onStack(["exec","-T","postgres","pg_restore","-U","postgres","-d","postgres","--create","--exit-on-error"],database);
    content("tar","-C","/content","-xf","-")(objects);
  }finally{
    onStack(["unpause","mailpit"]);
    onStack(["start",...writers]);
  }

  await expect.poll(()=>status().state,{timeout:400000,intervals:[5000]}).toBe("accepted_by_transport");
  interface Captured {ID:string;To:{Address:string}[]}
  const list=await (await request.get(mailbox+"messages?limit=200",{headers:authorization})).json() as {messages:Captured[]};
  const [captured,...others]=list.messages.filter(x=>x.To[0].Address==="restored@example.org");
  expect(others).toHaveLength(0);
  const detail=await (await request.get(mailbox+"message/"+captured.ID,{headers:authorization})).json() as
    {Attachments:{PartID:string}[]};
  const part=await (await request.get(mailbox+"message/"+captured.ID+"/part/"+detail.Attachments[0].PartID,
    {headers:authorization})).body();
  expect(part.equals(report)).toBe(true);
  expect(verifyDkim(await (await request.get(mailbox+"message/"+captured.ID+"/raw",{headers:authorization})).text()).verified).toBe(true);
});
