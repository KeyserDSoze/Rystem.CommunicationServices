import {execFileSync} from "node:child_process";
import {existsSync,readFileSync,writeFileSync} from "node:fs";
import {resolve} from "node:path";

export const state=process.env.RYSTEM_E2E_STATE??"";
if(!state)throw new Error("Set RYSTEM_E2E_STATE, or run tools/e2e/run-portal-e2e.sh.");
const root=resolve(__dirname,"../../..");
export const info=JSON.parse(readFileSync(state+"/stack.json","utf8")) as
  {project:string;host:string;adminPort:number;apiPort:number;mailPort:number;receiverPort:number;subnet:string;mailPassword:string;spkiPin:string;
    userPort:number;idpPort:number;hubPort:number;hooksPort:number};
/** The mail settings page, on a name of its own, and the stack's synthetic identity provider. */
export const userOrigin=`https://my.${info.host}:${info.userPort}`;
export const identityIssuer="https://id.rystem-e2e-bounce.org:8443";
/** What the mail test leaves for the test of the mail settings page. */
export const memberSession=state+"/member-session.json";

/** Publishes a record in the stack's DNS stub; an MX value is "preference host", an SRV value its four parts. */
export function publish(name:string,value:string,type:"TXT"|"MX"|"A"|"PTR"|"SRV"="TXT"){
  execFileSync("python3",[root+"/tools/e2e/dns_stub.py","add","--records",state+"/dns/records.json","--type",type,name,value]);
}
/** Removes every record of a name from the stub, as replacing a record does. */
export function unpublish(name:string){
  execFileSync("python3",[root+"/tools/e2e/dns_stub.py","remove","--records",state+"/dns/records.json",name]);
}
/** The values the stub answers for a name, which the simulated provider also writes. */
export function published(name:string):string[]{
  return (JSON.parse(readFileSync(state+"/dns/records.json","utf8")) as Record<string,string[]>)[name]??[];
}
/** Checks a captured message with an independent DKIM implementation against the published record. */
export function verifyDkim(wire:string):{verified:boolean;record:string}{
  return JSON.parse(execFileSync("docker",["compose","-p",info.project,"--env-file",state+"/env","-f",root+"/deploy/compose.e2e.yml",
    "run","--rm","-T","verify"],{input:wire,encoding:"utf8",stdio:["pipe","pipe","pipe"]}));
}
/** Returns a captured message the way a receiving server would: a delivery report to its return path, found
 * through the published records and sent over STARTTLS. */
export function bounceBack(wire:string):{mx:string;tls:string;reply:number;relayRefused:boolean}{
  return JSON.parse(execFileSync("docker",["compose","-p",info.project,"--env-file",state+"/env","-f",root+"/deploy/compose.e2e.yml",
    "run","--rm","-T","bouncer"],{input:wire,encoding:"utf8",stdio:["pipe","pipe","pipe"]}));
}
/** Writes to a mailbox as another organization's mail server would: MX lookup, STARTTLS, one recipient. */
export function deliver(message:{from:string;to:string;subject:string;body:string;via?:string}):{mx:string;recipient:string;data:string|null}{
  return JSON.parse(execFileSync("docker",["compose","-p",info.project,"--env-file",state+"/env","-f",root+"/deploy/compose.e2e.yml",
    "run","--rm","-T","sender"],{input:JSON.stringify(message),encoding:"utf8",stdio:["pipe","pipe","pipe"]}));
}
/** One action of a mail program (tools/e2e/mail_client.py): reading over IMAP or sending over SMTP. */
export function mailProgram<T>(request:Record<string,string>):T{
  return JSON.parse(execFileSync("docker",["compose","-p",info.project,"--env-file",state+"/env","-f",root+"/deploy/compose.e2e.yml",
    "run","--rm","-T","client"],{input:JSON.stringify(request),encoding:"utf8",stdio:["pipe","pipe","pipe"]}));
}
/** The lab application that receives webhooks (tools/e2e/webhook_receiver.py): what it got and how it answers.
 * A body goes in on the standard input, so that a signing secret is never an argument. */
export function receiver<T>(method:"GET"|"PUT",path:string,body?:unknown):T{
  return JSON.parse(execFileSync("curl",["--silent","--show-error","--fail","--noproxy","*","--cacert",state+"/tls/ca.crt",
    "--request",method,...(body?["--data-binary","@-"]:[]),`https://127.0.0.1:${info.hooksPort}${path}`],
    {input:body?JSON.stringify(body):"",encoding:"utf8"}));
}
/** How many message objects the listener keeps, and whether any of them holds the text in clear. */
export function storedContent(text:string):{objects:number;readable:boolean}{
  const [objects,readable]=execFileSync("docker",["compose","-p",info.project,"--env-file",state+"/env","-f",root+"/deploy/compose.e2e.yml",
    "exec","-T","mx","sh","-c",`find /content -type f | wc -l; grep -rlF -- "$1" /content | wc -l`,"sh",text],{encoding:"utf8"}).trim().split(/\s+/).map(Number);
  return {objects,readable:readable>0};
}
const compose=["compose","-p",info.project,"--env-file",state+"/env","-f",root+"/deploy/compose.e2e.yml"];
/** docker compose on this stack, for what a journey does to it: the output as bytes. */
export const onStack=(args:string[],input?:Buffer)=>execFileSync("docker",[...compose,...args],
  {input,stdio:["pipe","pipe","pipe"],maxBuffer:256*1024*1024});
/** Restarts one service of the stack, as an upgrade or a crash would. */
export const restart=(service:string)=>{execFileSync("docker",[...compose,"restart",service],{stdio:"pipe"});};
/** How many objects of the content store carry this identifier. */
export const storedObjects=(id:string)=>Number(execFileSync("docker",[...compose,"exec","-T","mx","sh","-c",
  `find /content -type f -name "*$1*" | wc -l`,"sh",id.replaceAll("-","")],{encoding:"utf8"}).trim());
/** What these services wrote to their logs. */
export const logs=(...services:string[])=>execFileSync("docker",[...compose,"logs","--no-color",...services],
  {encoding:"utf8",maxBuffer:64*1024*1024});

/** The password of the capture server's SMTP account. */
export const relayPassword=()=>/^SMTP_PASSWORD=(.+)$/m.exec(readFileSync(state+"/env","utf8"))![1];
export const initialPassword=()=>readFileSync(state+"/password","utf8").trim();

const saved=state+"/platform.json";
export interface Account {password:string;secret:string;lastStep:number}
export const savePlatform=(account:Account)=>writeFileSync(saved,JSON.stringify(account),{mode:0o600});
export function platform():Account{
  if(!existsSync(saved))throw new Error("The portal project must run first.");
  return JSON.parse(readFileSync(saved,"utf8"));
}
export const platformSession=state+"/platform-session.json";
