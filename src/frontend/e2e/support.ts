import {expect,type Page} from "@playwright/test";
import {execFileSync} from "node:child_process";
import {createHash,createHmac,randomBytes,randomUUID} from "node:crypto";
import {writeFileSync} from "node:fs";
import {type Account,info,publish,state} from "./stack";

export const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
export const field=(page:Page,name:string)=>page.getByLabel(name,{exact:true});
export const secretValue=()=>"e2e-"+randomBytes(18).toString("base64url");

/** The value behind one of the portal's copy buttons, through the real clipboard. */
export async function copied(page:Page,label:string,index=0):Promise<string>{
  await page.evaluate(()=>navigator.clipboard.writeText(""));
  await page.getByRole("button",{name:"Copy "+label,exact:true}).nth(index).click();
  await expect.poll(()=>page.evaluate(()=>navigator.clipboard.readText())).not.toBe("");
  return page.evaluate(()=>navigator.clipboard.readText());
}

/** A value of one DNS record on the guided screen, as an administrator copies it. */
export async function copiedFrom(page:Page,purpose:string,label:string){
  await page.evaluate(()=>navigator.clipboard.writeText(""));
  await page.getByTestId("dns-record-"+purpose).getByRole("button",{name:"Copy "+label,exact:true}).click();
  await expect.poll(()=>page.evaluate(()=>navigator.clipboard.readText())).not.toBe("");
  return page.evaluate(()=>navigator.clipboard.readText());
}

// RFC 6238 with the server's parameters (SHA-1, 6 digits, 30 seconds).
function totp(secret:string,step:number){
  const bits=[...secret].map(c=>"ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".indexOf(c).toString(2).padStart(5,"0")).join("");
  const key=Buffer.from((bits.match(/.{8}/g)??[]).map(byte=>parseInt(byte,2)));
  const counter=Buffer.alloc(8);counter.writeBigUInt64BE(BigInt(step));
  const mac=createHmac("sha1",key).update(counter).digest();
  return String((mac.readUInt32BE(mac[19]&15)&0x7fffffff)%1000000).padStart(6,"0");
}
/** A code works once: take the next unused time step, waiting while the server would not accept it yet. */
export async function nextCode(page:Page,account:Account):Promise<string>{
  const current=()=>Math.floor(Date.now()/30000);
  while(account.lastStep+1>current()+1)await page.waitForTimeout(1000);
  account.lastStep=Math.max(account.lastStep+1,current());
  return totp(account.secret,account.lastStep);
}

export async function submitPassword(page:Page,username:string,password:string,organization=""){
  await field(page,"Username").fill(username);
  await field(page,"Organization ID (optional)").fill(organization);
  await field(page,"Password").fill(password);
  await button(page,"Sign in").click();
}
export async function signIn(page:Page,account:Account,username:string,organization=""){
  await submitPassword(page,username,account.password,organization);
  await field(page,"Authenticator or recovery code").fill(await nextCode(page,account));
  await button(page,"Verify code").click();
  await expect(button(page,"Sign out")).toBeVisible();
  await expect(button(page,"Account section")).toBeVisible();
}
/** Temporary password, new password, authenticator, recovery codes, sign-in with a code. */
export async function firstAccess(page:Page,username:string,temporary:string,organization=""):Promise<Account>{
  const account:Account={password:secretValue(),secret:"",lastStep:0};
  await page.goto("/");
  await submitPassword(page,username,temporary,organization);
  await field(page,"Current password").fill(temporary);
  await field(page,"New password").fill(account.password);
  await field(page,"Confirm new password").fill(account.password);
  await button(page,"Change password").click();
  await expect(page.getByText("Password changed. Sign in again.")).toBeVisible();
  await submitPassword(page,username,account.password,organization);
  await button(page,"Show setup key").click();
  await expect(page.getByRole("img",{name:"QR code for the authenticator app"})).toBeVisible();
  account.secret=(await copied(page,"Setup key")).replace(/\s/g,"");
  await field(page,"Code from the app").fill(await nextCode(page,account));
  await button(page,"Confirm code").click();
  await button(page,"I saved the codes").click();
  await signIn(page,account,username,organization);
  return account;
}

export interface Resources {domain:string;sender:string;senderId:string;key:string}
/** Domain, DNS proof, DKIM, sender and API key, through the portal. */
export async function setUpSending(page:Page,domain:string,displayName:string):Promise<Resources>{
  const sender="sender@"+domain;
  await button(page,"Domains section").click();
  await field(page,"Domain name").fill(domain);
  await button(page,"Register domain").click();
  await expect(page.getByText(domain,{exact:true})).toBeVisible();

  // Manual verification and DKIM keys are under "Advanced"; before publishing, the portal says what is missing.
  await button(page,"Advanced: "+domain).click();
  await button(page,"Verify DNS").click();
  await expect(page.getByRole("alert").filter({hasText:"DNS record not found"})).toBeVisible();
  publish(await copied(page,"TXT record name"),await copied(page,"TXT record value"));
  await button(page,"Verify DNS").click();
  await expect(page.getByText("Verified · Enabled",{exact:true})).toBeVisible();

  await button(page,"Generate pending DKIM key").click();
  await expect(page.getByRole("button",{name:"Copy DKIM TXT value"})).toBeVisible();
  publish(await copied(page,"DKIM TXT name"),await copied(page,"DKIM TXT value"));
  await button(page,"Verify DKIM publication").click();
  await expect(page.getByText("Publication verified")).toBeVisible();
  await button(page,"Activate DKIM key").click();
  await button(page,"Confirm DKIM activation").click();
  await expect(page.getByText(/ · Active$/)).toBeVisible();

  await button(page,"Senders section").click();
  await button(page,domain).click();
  await field(page,"Sender address").fill(sender);
  await field(page,"Display name (optional)").fill(displayName);
  await button(page,"Create sender").click();
  await expect(page.getByText(sender,{exact:true})).toBeVisible();
  const senderId=await copied(page,"Sender ID");

  await button(page,"API keys section").click();
  await button(page,"New API key").click();
  await field(page,"Key name").fill("End to end");
  await button(page,sender).click();
  await button(page,"Issue key").click();
  const key=await copied(page,"API key secret");
  await button(page,"Hide credential permanently").click();
  await button(page,"Refresh API keys").click();
  await expect(page.getByText("End to end",{exact:true})).toBeVisible();
  return {domain,sender,senderId,key};
}

/** Script errors, policy violations and refused requests that a user would not see as such. */
export async function watch(page:Page){
  const problems:string[]=[],refused:string[]=[];
  page.on("pageerror",error=>problems.push("script: "+error.message));
  page.on("response",response=>{
    if(response.status()>=400)refused.push(`${response.status()} ${response.request().method()} ${new URL(response.url()).pathname}`);
  });
  await page.exposeFunction("reportViolation",(text:string)=>problems.push("policy: "+text));
  await page.addInitScript(()=>document.addEventListener("securitypolicyviolation",
    event=>(window as unknown as {reportViolation(text:string):void}).reportViolation(event.violatedDirective+" "+event.blockedURI)));
  return {problems,refused};
}

/** One request of an application to the public API through the edge: the status and the answer. */
export function callApi(application:Resources,path:string,...args:string[]):[string,string]{
  const [answer,status]=execFileSync("curl",["--silent","--show-error","--noproxy","*","--cacert",state+"/tls/ca.crt",
    "-H","Authorization: Bearer "+application.key,"--write-out","\n%{http_code}",...args,
    `https://${info.host}:${info.apiPort}/api/email/${path}`],{encoding:"utf8"}).split("\n");
  return [status,answer];
}
/** One request per file: the body is the file itself, as docs/public-email-api.md shows. */
export function uploadFile(application:Resources,name:string,bytes:Buffer):[string,string]{
  const file=state+"/upload.bin";
  writeFileSync(file,bytes,{mode:0o600});
  return callApi(application,"uploads","-H","Idempotency-Key: "+randomUUID(),"-H","Content-Type: application/octet-stream",
    "-H","Rystem-Sender-Id: "+application.senderId,"-H","Rystem-From: "+application.sender,
    "-H","Rystem-File-Name: "+encodeURIComponent(name),
    "-H","Rystem-Content-SHA256: "+createHash("sha256").update(bytes).digest("hex"),"--data-binary","@"+file);
}
/** An upload that was checked and can be sent. */
export function staged(application:Resources,name:string,bytes:Buffer):string{
  const [status,answer]=uploadFile(application,name,bytes);
  expect(status,answer).toBe("201");
  const body=JSON.parse(answer) as {uploadId:string;scan:string};
  expect(body.scan).toBe("clean");
  return body.uploadId;
}
