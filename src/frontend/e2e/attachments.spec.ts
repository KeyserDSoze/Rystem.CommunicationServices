import {expect,test} from "@playwright/test";
import {execFileSync} from "node:child_process";
import {createHash,randomBytes,randomUUID} from "node:crypto";
import {writeFileSync} from "node:fs";
import {info,logs,platformSession,restart,state,storedContent,storedObjects,verifyDkim} from "./stack";
import {button,copied,field,firstAccess,type Resources,secretValue,setUpSending,watch} from "./support";

// 001: an application uploads files and sends them with a message, against the real backend. The scanner is the
// stand-in of tools/e2e/clamd_stub.py, which knows only the standard antivirus test file.
test.use({storageState:platformSession});

const api="https://"+info.host+":"+info.apiPort+"/api/email/";
const mailbox="http://127.0.0.1:"+info.mailPort+"/api/v1/";
const authorization={Authorization:"Basic "+Buffer.from("rystem:"+info.mailPassword).toString("base64")};
const testFile="X5O!P%@AP[4\\PZX54(P^)7CC)7}$"+"EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";

function call(application:Resources,path:string,...args:string[]):[string,string]{
  const [answer,status]=execFileSync("curl",["--silent","--show-error","--noproxy","*","--cacert",state+"/tls/ca.crt",
    "-H","Authorization: Bearer "+application.key,"--write-out","\n%{http_code}",...args,api+path],{encoding:"utf8"}).split("\n");
  return [status,answer];
}
/** One request per file: the body is the file itself, as docs/public-email-api.md shows. */
function upload(application:Resources,name:string,bytes:Buffer):[string,string]{
  const file=state+"/upload.bin";
  writeFileSync(file,bytes,{mode:0o600});
  return call(application,"uploads","-H","Idempotency-Key: "+randomUUID(),"-H","Content-Type: application/octet-stream",
    "-H","Rystem-Sender-Id: "+application.senderId,"-H","Rystem-From: "+application.sender,
    "-H","Rystem-File-Name: "+encodeURIComponent(name),
    "-H","Rystem-Content-SHA256: "+createHash("sha256").update(bytes).digest("hex"),"--data-binary","@"+file);
}
const staged=(application:Resources,name:string,bytes:Buffer)=>{
  const [status,answer]=upload(application,name,bytes);
  expect(status,answer).toBe("201");
  const body=JSON.parse(answer) as {uploadId:string;scan:string};
  expect(body.scan).toBe("clean");
  return body.uploadId;
};

test("files are uploaded, survive a restart, leave signed and are removed when nothing needs them",async({page,browser,request})=>{
  test.setTimeout(420000);
  await page.goto("/");
  await button(page,"Organizations section").click();
  const temporary=secretValue();
  await field(page,"Organization name").fill("Globex");
  await field(page,"Initial administrator username").fill("owner");
  await field(page,"Temporary password").fill(temporary);
  await field(page,"Confirm temporary password").fill(temporary);
  await button(page,"Create organization").click();
  const organization=await copied(page,"New organization ID");

  const own=await browser.newContext({storageState:{cookies:[],origins:[]}});
  const member=await own.newPage();
  const seen=await watch(member);
  await firstAccess(member,"owner",temporary,organization);
  const application=await setUpSending(member,"rystem-e2e-globex.org","Globex");
  await button(member,"Delivery section").click();
  await button(member,"Platform relay").click();
  await button(member,"Save delivery settings").click();
  await expect(member.getByText("Delivery settings saved.",{exact:true})).toBeVisible();
  // The organization's rules: the virus check is required and this server has a scanner.
  await button(member,"Attachments section").click();
  await expect(member.getByText("Virus check of attached files",{exact:true})).toBeVisible();
  await expect(member.getByText(/No virus scanner is set up|Attachments are switched off/)).toHaveCount(0);

  const marker="globex-content-"+randomUUID();
  const report=Buffer.concat([Buffer.from(marker),randomBytes(3*1024*1024)]);
  const name="Quarterly zq7 città.bin";
  const kept=staged(application,name,report);
  expect(storedObjects(kept)).toBe(1);
  expect(storedContent(marker).readable).toBe(false);
  const [refused,why]=upload(application,"invoice.txt",Buffer.from(testFile));
  expect([refused,JSON.parse(why)]).toEqual(["422",{code:"malware_detected"}]);

  // A staged file and the reference to it outlive the process that took it.
  restart("application");
  await expect.poll(()=>call(application,"uploads/"+kept)[0],{timeout:90000,intervals:[2000,3000,5000]}).toBe("200");
  const [status,accepted]=call(application,"messages","-H","Idempotency-Key: files-1","-H","Content-Type: application/json",
    "--data-binary",JSON.stringify({senderId:application.senderId,from:application.sender,recipients:["files@example.org"],
      subject:"Your report",textBody:"The report is attached.",attachments:[{uploadId:kept}]}));
  expect(status,accepted).toBe("202");
  const message=(JSON.parse(accepted) as {messageId:string}).messageId;
  await expect.poll(()=>{
    const [code,answer]=call(application,"messages/"+message);
    return code==="200"?(JSON.parse(answer) as {state:string}).state:"HTTP "+code;
  },{timeout:90000,intervals:[2000,3000,5000]}).toBe("accepted_by_transport");

  interface Captured {ID:string;From:{Address:string}}
  const list=await (await request.get(mailbox+"messages",{headers:authorization})).json() as {messages:Captured[]};
  const [captured,...others]=list.messages.filter(x=>x.From.Address===application.sender);
  expect(others).toHaveLength(0);
  const detail=await (await request.get(mailbox+"message/"+captured.ID,{headers:authorization})).json() as
    {Attachments:{PartID:string;FileName:string;Size:number}[]};
  expect(detail.Attachments.map(x=>x.FileName)).toEqual([name]);
  const part=await (await request.get(mailbox+"message/"+captured.ID+"/part/"+detail.Attachments[0].PartID,
    {headers:authorization})).body();
  expect(part.equals(report)).toBe(true);
  expect(verifyDkim(await (await request.get(mailbox+"message/"+captured.ID+"/raw",{headers:authorization})).text()).verified).toBe(true);

  // An upload nobody refers to is removed once deleted; the file of a sent message stays until its content is erased.
  const unused=staged(application,"draft.txt",randomBytes(1000));
  expect(storedObjects(unused)).toBe(1);
  expect(call(application,"uploads/"+unused,"--request","DELETE")[0]).toBe("204");
  expect(call(application,"uploads/"+kept,"--request","DELETE")[0]).toBe("204");
  await expect.poll(()=>storedObjects(unused),{timeout:180000,intervals:[5000]}).toBe(0);
  expect(storedObjects(kept)).toBe(1);

  const written=logs("application","delivery","email-edge");
  for(const secret of ["zq7","files@example.org",marker,application.key,"The report is attached."])
    expect(written.includes(secret),"a log holds "+secret.slice(0,6)).toBe(false);
  expect(seen.problems).toEqual([]);
});
