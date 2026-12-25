import {Page,Route} from "@playwright/test";

export const tenantId="22222222-2222-4222-8222-222222222222";
export const identity={id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false};
export const senderId="33333333-3333-4333-8333-333333333333",otherSenderId="55555555-5555-4555-8555-555555555555";
export const keyId="99999999-9999-4999-8999-999999999999";
export const templateId="44444444-4444-4444-8444-444444444444";
export const messageId="66666666-6666-4666-8666-666666666666";
const sender=(id:string,address:string)=>({id,domainId:"77777777-7777-4777-8777-777777777777",address,enabled:true,version:0,displayName:null,profileVersion:0});
const key={id:keyId,name:"Shop",createdAt:"2026-01-01T00:00:00Z",expiresAt:"2099-01-01T00:00:00Z",revokedAt:null,replacedBy:null,
  grants:[{action:"email.send",target:"sender",targetId:senderId}]};
const codes=["domain_verified","dns_proof","dkim_active","sender_enabled","api_key","transport","queue","retention","public_api","test_message"];
const readiness={state:"ready",publicApiBaseUrl:"https://api.acme-mail.com",exampleSenderId:senderId,exampleFrom:"news@acme.org",
  checks:codes.map(code=>({code,state:"ok",reason:null,until:null}))};

export interface Version {number:number;state:"draft"|"published"|"retired";revision:number;publishedAt:string|null;subject:string|null;
  htmlBody:string|null;textBody:string|null;textGenerated:boolean;sampleVariables:unknown;variables:string[];warnings:string[];lists:string[];flags:string[]}
export const version=(number:number,extra:Partial<Version>={}):Version=>({number,state:"draft",revision:1,publishedAt:null,subject:null,
  htmlBody:null,textBody:null,textGenerated:false,sampleVariables:null,variables:[],warnings:[],lists:[],flags:[],...extra});
export const order=(extra:Partial<Version>={}):Version=>version(1,{subject:"Order {{number}}",
  htmlBody:"<p>Dear {{name}}</p>",variables:["number","name","items","items.title","gift"],lists:["items"],flags:["gift"],...extra});

export interface Template {name:string;archived:boolean;current:number|null;revision:number;versions:Version[];
  usage:{allSenders:boolean;senderIds:string[];allKeys:boolean;keyIds:string[]}}
export const template=(versions:Version[]=[],extra:Partial<Template>={}):Template=>({name:"Order",archived:false,current:null,revision:1,versions,
  usage:{allSenders:true,senderIds:[],allKeys:true,keyIds:[]},...extra});
export const published=(number:number,extra:Partial<Version>={})=>order({number,state:"published",publishedAt:"2026-12-24T09:00:00+00:00",
  textBody:"Dear {{name}}",textGenerated:true,...extra});

export interface Server {
  off:boolean;templates:Template[];
  /** Every change, as "action" and body. */
  writes:{action:string;body:any}[];reads:string[];
  /** Answers that replace the next ones for an action. */
  refuse:Record<string,{status:number;body:object;retry?:string}|undefined>;
  preview:{subject:string;htmlBody:string|null;textBody:string|null;textGenerated:boolean;warnings:string[]};
  /** Holds back the answer of an action until it resolves. */
  hold:Record<string,Promise<void>|undefined>;
}

const summary=(x:Template)=>({id:templateId,name:x.name,currentVersion:x.current,
  draftVersion:x.versions.find(v=>v.state==="draft")?.number??null,archived:x.archived,revision:x.revision});
const detail=(x:Template)=>({...summary(x),usage:x.usage,warnings:null,
  versions:x.versions.map(v=>({number:v.number,state:v.state,revision:v.revision,publishedAt:v.publishedAt}))});

export async function portal(page:Page,changes:Partial<Server>={},language:"en"|"it"="en",platform=false):Promise<Server>{
  const server:Server={off:false,templates:[],writes:[],reads:[],refuse:{},hold:{},
    preview:{subject:"Order 17",htmlBody:"<p>Dear Ada</p>",textBody:"Dear Ada",textGenerated:true,warnings:["generated_text"]},...changes};
  const post=async(route:Route,action:string,answer:()=>{status?:number;json:unknown})=>{
    const req=route.request();
    if(req.headers()["x-csrf-token"]!=="synthetic-csrf")return route.fulfill({status:400,json:{code:"csrf_invalid"}});
    server.writes.push({action,body:req.postDataJSON()});
    await server.hold[action];
    const refusal=server.refuse[action];
    if(refusal)return route.fulfill({status:refusal.status,json:refusal.body,headers:refusal.retry?{"Retry-After":refusal.retry}:{}});
    return route.fulfill(answer() as {status?:number;json:unknown});
  };
  await page.route("**/api/admin/**",async route=>{
    const req=route.request(),url=new URL(req.url()),path=url.pathname.replace("/api/admin/",""),method=req.method();
    if(method==="GET")server.reads.push(path);
    if(path==="auth/me")return route.fulfill({json:{...identity,isPlatformAdministrator:platform}});
    if(path==="auth/csrf")return route.fulfill({json:{token:"synthetic-csrf"}});
    if(path==="email/senders")return route.fulfill({json:[sender(senderId,"news@acme.org"),sender(otherSenderId,"billing@acme.org")]});
    if(path==="email/api-keys")return route.fulfill({json:[key]});
    if(path==="email/readiness")return route.fulfill({json:readiness});
    if(path==="email/messages/"+messageId)return route.fulfill({json:{id:messageId,createdAt:"2026-12-24T09:00:00+00:00",completedAt:null,
      origin:"portal_test",state:"accepted_by_transport",failure:null,senderId,from:"news@acme.org",subject:"Order 17",retained:true,
      recipients:[{address:"owner@example.org",kind:"to",state:"accepted",replyCode:250,enhancedStatus:"2.0.0",updatedAt:"2026-12-24T09:00:01+00:00",bounce:null}],
      deliveries:[]}});
    if(!path.startsWith("email/templates")||server.off)return route.fulfill({status:404});
    const current=server.templates[0];
    if(path==="email/templates"){
      if(method==="GET")return route.fulfill({json:server.templates.map(summary)});
      return post(route,"create",()=>{
        server.templates.push(template([],{name:req.postDataJSON().name,revision:0}));
        return {status:201,json:detail(server.templates.at(-1)!)};
      });
    }
    const rest=path.slice(("email/templates/"+templateId).length);
    if(rest===""&&method==="GET")return route.fulfill({json:detail(current)});
    const numbered=rest.match(/^\/versions\/(\d+)(\/activate|\/retire)?$/);
    if(numbered){
      const found=current.versions.find(x=>x.number===Number(numbered[1]));
      if(!found)return route.fulfill({status:404,json:{code:"not_found"}});
      if(method==="GET"){await server.hold.version;return route.fulfill({json:found});}
      const action=numbered[2].slice(1);
      return post(route,action,()=>{
        if(action==="activate")current.current=found.number;else found.state="retired";
        current.revision++;
        return {json:detail(current)};
      });
    }
    const draft=current.versions.find(x=>x.state==="draft");
    if(rest==="/draft")return post(route,"draft",()=>{
      const from=current.versions.find(x=>x.number===req.postDataJSON().fromVersion);
      current.versions.push({...(from??version(1)),number:current.versions.length+1,state:"draft",revision:1,publishedAt:null,textGenerated:false});
      current.revision++;
      return {status:201,json:detail(current)};
    });
    if(rest==="/draft/save")return post(route,"save",()=>{
      const body=req.postDataJSON();
      Object.assign(draft!,{subject:body.subject,htmlBody:body.htmlBody||null,textBody:body.textBody||null,
        sampleVariables:body.sampleVariables??null,revision:draft!.revision+1});
      // Just enough of the server's analysis for the form.
      const names=[...(body.subject+body.htmlBody).matchAll(/\{\{([a-z]+)\}\}/g)].map(x=>x[1]);
      if(!draft!.lists.length)draft!.variables=[...new Set(names)];
      return {json:draft};
    });
    if(rest==="/draft/publish")return post(route,"publish",()=>{
      Object.assign(draft!,{state:"published",publishedAt:"2026-12-25T09:00:00+00:00",revision:draft!.revision+1});
      current.current=draft!.number;current.revision++;
      return {json:detail(current)};
    });
    if(rest==="/usage")return post(route,"usage",()=>{
      const body=req.postDataJSON();
      current.usage={allSenders:body.allSenders,senderIds:body.senderIds,allKeys:body.allKeys,keyIds:body.keyIds};current.revision++;
      return {json:detail(current)};
    });
    if(rest==="/archive")return post(route,"archive",()=>{current.archived=true;current.revision++;return {json:detail(current)};});
    if(rest==="/preview")return post(route,"preview",()=>{
      const found=current.versions.find(x=>x.number===req.postDataJSON().version)!;
      return {json:{number:found.number,state:found.state,...server.preview}};
    });
    if(rest==="/test-send")return post(route,"test",()=>({status:202,json:{messageId}}));
    return route.fulfill({status:404});
  });
  await page.goto("/");
  if(language==="it")await page.getByRole("button",{name:"Italiano",exact:true}).click();
  await page.getByRole("button",{name:language==="en"?"Templates section":"Sezione modelli",exact:true}).click();
  return server;
}
export const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
export const open=(page:Page,name="Order")=>button(page,"Open "+name).click();
export const bodies=(server:Server,action:string)=>server.writes.filter(x=>x.action===action).map(x=>x.body);
