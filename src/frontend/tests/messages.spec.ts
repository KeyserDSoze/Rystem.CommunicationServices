import {test,expect,Page} from "@playwright/test";

const tenantId="22222222-2222-4222-8222-222222222222";
const identity={id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false};
const senderId="33333333-3333-4333-8333-333333333333";
const sender=(id:string,address:string,enabled=true)=>({id,domainId:"44444444-4444-4444-8444-444444444444",address,enabled,version:0,displayName:null,profileVersion:0});
const senders=[sender(senderId,"noreply@example.com"),sender("55555555-5555-4555-8555-555555555555","old@example.com",false)];
const testId="66666666-6666-4666-8666-666666666666";
const failedId="77777777-7777-4777-8777-777777777777";
const purgedId="88888888-8888-4888-8888-888888888888";

const recipient=(state:string,extra:object={})=>({address:"owner@example.org",kind:"to",state,replyCode:null,enhancedStatus:null,
  updatedAt:"2026-12-24T09:00:00.123456+00:00",bounce:null,...extra});
const unit=(state:string,extra:object={})=>({transport:"platform_relay",state,attempts:0,nextAttemptAt:null,
  expiresAt:"2026-12-29T09:00:00+00:00",reason:null,replyCode:null,enhancedStatus:null,completedAt:null,...extra});
const message=(id:string,state:string,extra:object={})=>({id,createdAt:"2026-12-24T09:00:00.123456+00:00",completedAt:null,
  origin:"portal_test",state,failure:null,senderId,from:"noreply@example.com",subject:"Test message from your email portal",
  retained:true,recipients:[recipient("pending")],deliveries:[unit("pending")],...extra});
const waiting=message(testId,"pending");
const accepted=message(testId,"accepted_by_transport",{completedAt:"2026-12-24T09:00:05+00:00",
  recipients:[recipient("accepted",{replyCode:250,enhancedStatus:"2.0.0"})],
  deliveries:[unit("accepted",{attempts:1,replyCode:250,enhancedStatus:"2.0.0",completedAt:"2026-12-24T09:00:05+00:00"})]});
const deferred=(reason:string,transport="platform_relay")=>message(testId,"pending",{recipients:[recipient("deferred")],
  deliveries:[unit("pending",{transport,attempts:1,reason,nextAttemptAt:"2026-12-24T09:01:00+00:00"})]});

interface Server {
  writes:unknown[];queries:string[];reads:number;
  /** Answers of the followed message, in turn; the last one repeats. */
  detail:object[];
  list:object[];next:string|null;
  refusal?:{status:number;code:string;retry?:string};
}
async function portal(page:Page,changes:Partial<Server>={}):Promise<Server>{
  const server:Server={writes:[],queries:[],reads:0,detail:[accepted],list:[],next:null,...changes};
  await page.route("**/api/admin/**",async route=>{
    const req=route.request(),url=new URL(req.url()),path=url.pathname;
    if(path.endsWith("/auth/me"))return route.fulfill({json:identity});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    if(path.endsWith("/email/senders"))return route.fulfill({json:senders});
    if(path.endsWith("/messages/test")&&req.method()==="POST"){
      expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");
      server.writes.push(req.postDataJSON());
      const refusal=server.refusal;
      if(refusal)return route.fulfill({status:refusal.status,json:{code:refusal.code},headers:refusal.retry?{"Retry-After":refusal.retry}:{}});
      return route.fulfill({status:202,json:{id:testId}});
    }
    if(path.endsWith("/email/messages")){server.queries.push(url.search);return route.fulfill({json:{items:server.list,next:url.searchParams.has("after")?null:server.next}});}
    if(path.endsWith("/email/messages/"+testId)){
      const answer=server.detail[Math.min(server.reads,server.detail.length-1)];server.reads++;
      return route.fulfill({json:answer});
    }
    return route.fulfill({status:404});
  });
  await page.goto("/");
  await page.getByRole("button",{name:"Messages section",exact:true}).click();
  return server;
}
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
async function send(page:Page){
  const form=page.getByTestId("test-form");
  await form.getByRole("button",{name:"noreply@example.com",exact:true}).click();
  await form.getByLabel("Send to",{exact:true}).fill("owner@example.org");
  await form.getByRole("button",{name:"Send test email",exact:true}).click();
}

test("an administrator sends a test and follows it until the relay accepts it, without reloading",async({page})=>{
  const server=await portal(page,{detail:[waiting,message(testId,"sending",{deliveries:[unit("handing_off",{attempts:1})]}),accepted]});
  const form=page.getByTestId("test-form");
  await expect(form.getByRole("button",{name:"noreply@example.com",exact:true})).toBeVisible();
  await expect(form.getByRole("button",{name:"old@example.com",exact:true})).toHaveCount(0);
  await expect(button(page,"Send test email")).toBeDisabled();
  await send(page);
  const status=page.getByTestId("test-status");
  await expect(status).toContainText("Waiting to be sent");
  await expect(status).toContainText("Accepted by the mail relay",{timeout:10000});
  await expect(status).toContainText("This does not yet prove that it reached the mailbox. Check the inbox and the spam folder.");
  await expect(status).toContainText("owner@example.org");
  expect(server.writes).toEqual([{senderId,recipient:"owner@example.org"}]);
  const reads=server.reads;
  await page.waitForTimeout(3000);
  expect(server.reads).toBe(reads);
});

test("coming back to the screen picks up the test that is still waiting",async({page})=>{
  const server=await portal(page,{list:[waiting],detail:[waiting,accepted]});
  await expect(page.getByTestId("test-status")).toContainText("Accepted by the mail relay",{timeout:10000});
  await expect(page.getByTestId("message-"+testId)).toContainText("Accepted by the mail relay");
  expect(server.writes).toEqual([]);
});

test("following slows down and stops by itself, so the portal never floods the server",async({page})=>{
  await page.clock.install();
  const server=await portal(page,{detail:[waiting]});
  await send(page);
  await expect(page.getByTestId("test-status")).toContainText("Waiting to be sent");
  for(let second=0;second<360;second++){await page.clock.runFor(1000);await page.waitForTimeout(5);}
  await expect(page.getByTestId("test-status")).toContainText("This page stopped checking.");
  const reads=server.reads;
  expect(reads).toBeGreaterThan(10);
  expect(reads).toBeLessThan(60);
  await page.clock.runFor(60000);
  expect(server.reads).toBe(reads);
  await page.getByTestId("test-status").getByRole("button",{name:"Check again",exact:true}).click();
  await expect.poll(()=>server.reads).toBeGreaterThan(reads);
});

test("a relay that refuses the password is explained in plain words with what to do",async({page})=>{
  await portal(page,{detail:[deferred("auth_failed","tenant_relay")]});
  await send(page);
  const status=page.getByTestId("test-status");
  await expect(status).toContainText("Waiting to try again");
  await expect(status).toContainText("The mail relay refused the user name or password.");
  await expect(status).toContainText("The next attempt is");
  await status.getByRole("button",{name:"Open Delivery",exact:true}).click();
  await expect(page.getByRole("heading",{name:"Delivery",exact:true}).first()).toBeVisible();
});

test("only the platform operator can repair the platform relay",async({page})=>{
  await portal(page,{detail:[deferred("auth_failed")]});
  await send(page);
  const status=page.getByTestId("test-status");
  await expect(status).toContainText("Ask the platform administrator to check the platform relay.");
  await expect(status.getByRole("button",{name:"Open Delivery",exact:true})).toHaveCount(0);
});

test("a test message the content check refuses or cannot make is said on the form",async({page})=>{
  const server=await portal(page,{refusal:{status:422,code:"content_rejected"}});
  const refused=page.getByTestId("test-refusal");
  await send(page);
  await expect(refused).toContainText("This message was not sent: it looks like spam or abuse. Change its content and try again.");
  server.refusal={status:503,code:"content_check_unavailable"};
  await button(page,"Send test email").click();
  await expect(refused).toContainText("This message was not sent: it could not be checked for spam and abuse. Try again in a few minutes.");
  await page.getByRole("button",{name:"Italiano",exact:true}).click();
  await expect(refused).toContainText("Il messaggio non è stato inviato: non è stato possibile controllare che non sia spam o un abuso. Riprova tra qualche minuto.");
});

test("a refused test says why and where to solve it",async({page})=>{
  const server=await portal(page,{refusal:{status:409,code:"recipient_suppressed"}});
  const refused=page.getByTestId("test-refusal");
  await send(page);
  await expect(refused).toContainText("This address is on the suppression list, so nothing is sent to it.");
  await expect(refused.getByRole("button",{name:"Open Suppressions",exact:true})).toBeVisible();
  for(const [code,text,link] of [
    ["sender_not_ready","This sender cannot send yet: it must be enabled and its domain verified.","Open Domains"],
    ["transport_not_configured","No delivery option is set up yet.","Open Delivery"],
    ["sending_on_hold","Sending is held for your organization after repeated bounces.","Open Suppressions"]] as const){
    server.refusal={status:409,code};
    await button(page,"Send test email").click();
    await expect(refused).toContainText(text);
    await expect(refused.getByRole("button",{name:link,exact:true})).toBeVisible();
  }
  server.refusal={status:429,code:"test_limit_reached",retry:"1750"};
  await button(page,"Send test email").click();
  await expect(refused).toContainText("Ten test messages can be sent in an hour. Try again in 30 minutes.");
  server.refusal={status:400,code:"recipient_invalid"};
  await button(page,"Send test email").click();
  await expect(refused).toContainText("Enter one complete email address.");
  await expect(page.getByTestId("test-status")).toHaveCount(0);
});

test("the list shows every recipient, filters, pages and opens the details",async({page})=>{
  const failed=message(failedId,"failed",{origin:"api_key",failure:"permanent_failure",subject:"Invoice 7",
    recipients:[recipient("accepted",{address:"first@example.org"}),recipient("rejected",{address:"second@example.org",kind:"cc",replyCode:550,enhancedStatus:"5.1.1"})],
    deliveries:[unit("rejected",{transport:"tenant_relay",attempts:2,reason:"relay_reply",replyCode:550,enhancedStatus:"5.1.1"})]});
  const purged=message(purgedId,"accepted_by_transport",{origin:"api_key",subject:null,retained:false,
    recipients:[recipient("accepted",{address:null})]});
  const server=await portal(page,{list:[failed,purged],next:purgedId});
  const first=page.getByTestId("message-"+failedId);
  await expect(first).toContainText("Invoice 7");
  await expect(first).toContainText("first@example.org — Accepted by the relay");
  await expect(first).toContainText("Cc second@example.org — Refused by the mail server");
  await expect(first).toContainText("Not sent");
  await expect(first).not.toContainText("Test");
  await expect(page.getByTestId("message-"+purgedId)).toContainText("Subject no longer kept");
  await expect(page.getByTestId("message-"+purgedId)).toContainText("Address no longer kept");

  await first.getByRole("button",{name:"Details",exact:true}).click();
  await expect(first).toContainText("550 5.1.1");
  await expect(first).toContainText("Own SMTP relay");
  await expect(first).toContainText("Attempts: 2");
  await first.getByRole("button",{name:"Hide details",exact:true}).click();
  await expect(first).not.toContainText("550 5.1.1");

  const filters=page.getByTestId("message-filters");
  await filters.getByRole("button",{name:"Not sent",exact:true}).click();
  await expect.poll(()=>server.queries.at(-1)).toBe("?limit=25&state=failed");
  await filters.getByRole("button",{name:"noreply@example.com",exact:true}).click();
  await expect.poll(()=>server.queries.at(-1)).toBe("?limit=25&state=failed&sender="+senderId);
  await filters.getByRole("button",{name:"Last 24 hours",exact:true}).click();
  await expect.poll(()=>server.queries.at(-1)).toMatch(new RegExp(`^\\?limit=25&state=failed&sender=${senderId}&from=\\d{4}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\dZ$`));
  await button(page,"Next page").click();
  await expect.poll(()=>server.queries.at(-1)).toContain("?limit=25&after="+purgedId+"&state=failed");
  await button(page,"First page").click();
  await expect.poll(()=>server.queries.at(-1)).not.toContain("after=");
});

test("the screen is in Italian too",async({page})=>{
  await portal(page,{list:[accepted]});
  await page.getByRole("button",{name:"Italiano",exact:true}).click();
  await expect(page.getByRole("heading",{name:"Invia un’email di prova"})).toBeVisible();
  await expect(page.getByTestId("message-"+testId)).toContainText("Accettato dal relay di posta");
});

test("a message sent from a mail program is listed without its subject",async({page})=>{
  await portal(page,{list:[message(purgedId,"accepted_by_transport",{origin:"mailbox",from:"anna@example.com",subject:null}),accepted]});
  const sent=page.getByTestId("message-"+purgedId);
  await expect(sent).toContainText("Subject not shown");
  await expect(sent).toContainText("Mail program");
  await expect(sent).toContainText("anna@example.com");
  await expect(sent).not.toContainText("no longer kept");
  await expect(page.getByTestId("message-"+testId)).toContainText("Test message from your email portal");
  await button(page,"Italiano").click();
  await expect(sent).toContainText("Oggetto non mostrato");
  await expect(sent).toContainText("Programma di posta");
});

test("a message from a mail program that cannot leave says why in plain words",async({page})=>{
  const stuck=(id:string,reason:string)=>message(id,"pending",{origin:"mailbox",subject:null,recipients:[recipient("deferred")],
    deliveries:[unit("pending",{attempts:1,reason,nextAttemptAt:"2026-12-24T09:01:00+00:00"})]});
  const refused=(id:string,failure:string)=>message(id,"failed",{origin:"mailbox",subject:null,failure,recipients:[recipient("failed")],
    deliveries:[unit("failed",{attempts:1,reason:failure})]});
  const deniedId="99999999-9999-4999-8999-999999999999";
  const list=[stuck(testId,"content_unavailable"),stuck(failedId,"content_unreadable"),refused(purgedId,"encoding_unsupported"),
    refused(deniedId,"authorization_denied")];
  await portal(page,{list});
  await page.route("**/api/admin/email/messages/*",route=>route.fulfill({json:list.find(x=>route.request().url().endsWith(x.id))}));
  const opened=async(id:string)=>{
    const card=page.getByTestId("message-"+id);
    await card.getByRole("button",{name:"Details",exact:true}).click();
    return card;
  };
  await expect(await opened(testId)).toContainText("cannot reach the stored message right now");
  await expect(await opened(failedId)).toContainText("cannot be read back");
  await expect(await opened(purgedId)).toContainText("accented letters or symbols");
  const denied=await opened(deniedId);
  await expect(denied).toContainText("permission to send");
  await expect(denied).not.toContainText("API key");
});

test("an answer that is not the contract is not shown",async({page})=>{
  await portal(page,{list:[{...accepted,state:"delivered"}]});
  await expect(page.getByRole("alert")).toHaveText("Service unavailable. Try again.");
  await expect(page.getByTestId("message-"+testId)).toHaveCount(0);
});

test("a message returned after it was accepted says so, and a partly returned one does not claim all",async({page})=>{
  const returned=(id:string,recipients:object[])=>message(id,"accepted_by_transport",{completedAt:"2026-12-24T09:00:05+00:00",recipients,
    deliveries:[unit("accepted",{attempts:1,completedAt:"2026-12-24T09:00:05+00:00"})]});
  const bounced=recipient("accepted",{bounce:"bounced"});
  await portal(page,{list:[returned(testId,[bounced,recipient("accepted",{address:"copy@example.org",bounce:"bounced"})]),
    returned(failedId,[bounced,recipient("accepted",{address:"copy@example.org"})])]});
  const all=page.getByTestId("message-"+testId),part=page.getByTestId("message-"+failedId);
  await expect(all).toContainText("Returned as undeliverable");
  await expect(all).not.toContainText("Accepted by the mail relay");
  await expect(part).toContainText("Accepted by the mail relay, but not for every recipient");
  await page.getByRole("button",{name:"Italiano",exact:true}).click();
  await expect(all).toContainText("Tornato come non recapitabile");
});

const event=(sequence:number,type:string,extra:object={})=>({sequence,type,occurredAt:`2026-12-24T09:0${sequence}:00.5+00:00`,
  recipientIndex:null,transport:"platform_relay",attempt:null,smtpCode:null,enhancedStatus:null,reason:null,...extra});

test("the detail of a message shows what happened, in order, in both languages",async({page})=>{
  const two=[recipient("accepted",{replyCode:250,enhancedStatus:"2.0.0"}),recipient("rejected",{address:"copy@example.org",kind:"cc",replyCode:550,enhancedStatus:"5.1.1"})];
  const summary=message(testId,"accepted_by_transport",{recipients:two,deliveries:[unit("accepted",{attempts:2})]});
  const detail={...summary,events:[event(1,"email.accepted"),
    event(2,"email.deferred",{recipientIndex:0,attempt:1,smtpCode:451,enhancedStatus:"4.7.1",reason:"throttled"}),
    event(3,"email.bounced",{recipientIndex:1,attempt:2,smtpCode:550,enhancedStatus:"5.1.1",reason:"mailbox_unknown"}),
    event(4,"email.relayed",{recipientIndex:0,attempt:2,smtpCode:250,enhancedStatus:"2.0.0"})]};
  await portal(page,{list:[summary],detail:[detail]});
  const card=page.getByTestId("message-"+testId);
  await expect(card.getByTestId("timeline")).toHaveCount(0);
  await card.getByRole("button",{name:"Details",exact:true}).click();
  const rows=card.getByTestId("timeline").getByRole("listitem");
  await expect(rows).toHaveCount(4);
  await expect(rows.nth(0)).toContainText("Taken in charge");
  await expect(rows.nth(1)).toContainText("Delayed, it will be retried — owner@example.org: the receiving server asked to slow down (451 4.7.1)");
  await expect(rows.nth(2)).toContainText("Returned as undeliverable — Cc copy@example.org: the address does not exist (550 5.1.1)");
  await expect(rows.nth(3)).toContainText("Accepted by the relay — owner@example.org (250 2.0.0)");
  await expect(card.getByTestId("timeline")).toContainText("Events are kept for 30 days.");
  await page.getByRole("button",{name:"Italiano",exact:true}).click();
  await expect(card.getByTestId("timeline")).toContainText("Cronologia");
  await expect(rows.nth(1)).toContainText("Rimandato, sarà ritentato — owner@example.org: il server che riceve ha chiesto di rallentare (451 4.7.1)");
  await expect(rows.nth(2)).toContainText("Tornato come non recapitabile — Cc copy@example.org: l'indirizzo non esiste (550 5.1.1)");
});

test("a message stopped by its attachments says why, in both languages",async({page})=>{
  const rejected=message(testId,"failed",{origin:"api_key",failure:"attachment_rejected",recipients:[recipient("failed")],
    deliveries:[unit("failed",{attempts:1,reason:"attachment_rejected"})]});
  const large=message(failedId,"failed",{origin:"api_key",failure:"message_too_large",recipients:[recipient("rejected",{replyCode:552,enhancedStatus:"5.3.4"})],
    deliveries:[unit("rejected",{attempts:1,reason:"message_too_large",replyCode:552,enhancedStatus:"5.3.4"})]});
  const scanning=message(purgedId,"pending",{origin:"api_key",recipients:[recipient("deferred")],
    deliveries:[unit("pending",{attempts:1,reason:"scanner_unavailable",nextAttemptAt:"2026-12-24T09:01:00+00:00"})]});
  const events={...rejected,events:[event(1,"email.failed",{recipientIndex:0,attempt:1,reason:"attachment_rejected"})]};
  await portal(page,{list:[rejected,large,scanning],detail:[events]});
  const first=page.getByTestId("message-"+testId),second=page.getByTestId("message-"+failedId),third=page.getByTestId("message-"+purgedId);
  await first.getByRole("button",{name:"Details",exact:true}).click();
  await expect(first).toContainText("The virus scanner found a threat in an attachment, so nothing was sent.");
  await expect(first.getByTestId("timeline").getByRole("listitem")).toContainText("an attachment was found to be unsafe");
  await second.getByRole("button",{name:"Details",exact:true}).click();
  await expect(second).toContainText("The message is larger than the mail relay accepts.");
  await third.getByRole("button",{name:"Details",exact:true}).click();
  await expect(third).toContainText("The virus scanner cannot be reached. The message waits until the attachments are checked.");
  await page.getByRole("button",{name:"Italiano",exact:true}).click();
  await expect(third).toContainText("L’antivirus non è raggiungibile. Il messaggio attende che gli allegati vengano controllati.");
  await second.getByRole("button",{name:"Dettagli",exact:true}).click();
  await expect(second).toContainText("Il messaggio è più grande di quanto accetti il relay di posta.");
  await first.getByRole("button",{name:"Dettagli",exact:true}).click();
  await expect(first).toContainText("L’antivirus ha trovato una minaccia in un allegato: non è stato inviato nulla.");
  await expect(first.getByTestId("timeline").getByRole("listitem")).toContainText("un allegato è risultato pericoloso");
});

test("an unknown kind of event is not shown",async({page})=>{
  await portal(page,{list:[accepted],detail:[{...accepted,events:[event(1,"email.opened")]}]});
  await page.getByTestId("message-"+testId).getByRole("button",{name:"Details",exact:true}).click();
  await expect(page.getByRole("alert")).toHaveText("Service unavailable. Try again.");
});

test("an open message keeps its timeline when the list is refreshed",async({page})=>{
  const detail={...accepted,events:[event(1,"email.accepted")]};
  await portal(page,{list:[accepted],detail:[detail]});
  const card=page.getByTestId("message-"+testId);
  await card.getByRole("button",{name:"Details",exact:true}).click();
  await expect(card.getByTestId("timeline")).toContainText("Taken in charge");
  const refreshed=page.waitForResponse(response=>response.url().endsWith("/email/messages/"+testId));
  await button(page,"Refresh messages").click();
  await refreshed;
  await expect(card.getByTestId("timeline")).toContainText("Taken in charge");
});
