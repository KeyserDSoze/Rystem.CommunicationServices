import {expect,test,type Page} from "@playwright/test";
import {execFileSync} from "node:child_process";
import {createHmac,randomUUID} from "node:crypto";
import {readFileSync} from "node:fs";
import {info,platformSession,state} from "./stack";
import {button,field,setUpSending,watch} from "./support";

// 013: a purchase at the stand-in hub, the buyer signing in as with Microsoft, usage, then a suspension.
test.describe.configure({mode:"serial"});

const directory=randomUUID(),person=randomUUID(),subscription="e2e-"+randomUUID(),domain="rystem-e2e-contoso.org";
let key="",senderId="";

/** One call to the stand-in hub's test interface, over TLS with the run's authority. */
function hub<T>(path:string,body?:object):T{
  const [answer,status]=execFileSync("curl",["--silent","--show-error","--noproxy","*","--cacert",state+"/tls/ca.crt",
    ...(body?["-H","Content-Type: application/json","--data-binary",JSON.stringify(body)]:[]),
    "--write-out","\n%{http_code}",`https://127.0.0.1:${info.hubPort}${path}`],{encoding:"utf8"}).split("\n");
  expect(status,path).toBe("200");
  return JSON.parse(answer) as T;
}
const bought=()=>hub<{confirmed:boolean;units:number;reports:number;status:string}>("/test/subscriptions/"+subscription);

/** An application sends through the public API: the status and the answer. */
function send(idempotency:string,recipients:string[]):[string,string]{
  const [answer,status]=execFileSync("curl",["--silent","--show-error","--noproxy","*","--cacert",state+"/tls/ca.crt",
    "-H","Authorization: Bearer "+key,"-H","Idempotency-Key: "+idempotency,"-H","Content-Type: application/json",
    "--data-binary",JSON.stringify({senderId,from:"sender@"+domain,recipients,subject:"Order",textBody:"Thank you."}),
    "--write-out","\n%{http_code}",`https://${info.host}:${info.apiPort}/api/email/messages`],{encoding:"utf8"}).split("\n");
  return [status,answer];
}

/** A test event of the hub, signed with the run's keys, padded to a size: the status the public edge answers. */
function webhook(size:number):string{
  const secrets=Object.fromEntries(readFileSync(state+"/env","utf8").split("\n").map(x=>x.split("=",2)));
  const id=randomUUID(),at=Math.floor(Date.now()/1000),body=JSON.stringify({test:true,padding:"x".repeat(size)});
  const signature=createHmac("sha256",secrets.HUB_SIGNING_SECRET).update(`${at}.${id}.webhook.test.${body}`).digest("hex");
  return execFileSync("curl",["--silent","--show-error","--noproxy","*","--cacert",state+"/tls/ca.crt",
    "-H","Content-Type: application/json","-H","X-API-Key: "+secrets.HUB_WEBHOOK_KEY,"-H",`X-Agic-Signature: t=${at},v1=${signature}`,
    "-H","X-Agic-Event-Id: "+id,"-H","X-Agic-Event-Type: webhook.test","-H","X-Agic-Idempotency-Key: e2e:"+id,
    "--data-binary","@-","--output","/dev/null","--write-out","%{http_code}",
    `https://${info.host}:${info.apiPort}/api/marketplace/webhook`],{input:body,encoding:"utf8"});
}

async function signInWithMicrosoft(page:Page){
  await page.goto("/");
  await button(page,"Sign in with Microsoft").click();
  await field(page,"Directory ID").fill(directory);
  await field(page,"Object ID").fill(person);
  await button(page,"Sign in").click();
  await expect(button(page,"Sign out")).toBeVisible();
}

test("the public edge passes a large webhook to the platform and stops an oversized one",()=>{
  expect([webhook(100),webhook(200000),webhook(300000)]).toEqual(["200","200","413"]);
});

test("a purchase creates the customer organization, whose buyer signs in with Microsoft and sends",async({page})=>{
  test.setTimeout(300000);
  expect(hub<{webhook:number}>("/test/purchase",{subscriptionId:subscription,tenantId:directory,objectId:person,
    organization:"Contoso Marketplace"}).webhook).toBe(200);
  await expect.poll(()=>bought().confirmed,{timeout:60000}).toBe(true);

  const seen=await watch(page);
  await signInWithMicrosoft(page);
  await expect(page.getByText("Organization administrator",{exact:true})).toBeVisible();
  await button(page,"Subscription section").click();
  await expect(page.getByText("Status: Active",{exact:true})).toBeVisible();
  await expect(page.getByText("Plan: business",{exact:true})).toBeVisible();

  ({senderId,key}=await setUpSending(page,domain,"Contoso"));
  await button(page,"Delivery section").click();
  await button(page,"Platform relay").click();
  await button(page,"Save delivery settings").click();
  await expect(page.getByText("Delivery settings saved.",{exact:true})).toBeVisible();

  // Two recipients accepted are two emails.
  const [status,answer]=send("order-1",["first@example.org","second@example.org"]);
  expect([status,answer]).toEqual(["202",expect.stringContaining("messageId")]);
  await expect.poll(()=>bought().units,{timeout:60000}).toBe(2);

  // A test from the portal is not counted; the next accepted message is, so the total tells them apart.
  await button(page,"Messages section").click();
  await field(page,"Send to").fill("owner@example.org");
  await page.getByTestId("test-form").getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(page.getByTestId("test-status")).toContainText("Accepted by the mail relay",{timeout:60000});
  expect(send("order-2",["third@example.org"])[0]).toBe("202");
  await expect.poll(()=>bought().units,{timeout:60000}).toBe(3);

  await button(page,"Subscription section").click();
  await expect(page.getByText("Reported for billing in this period: 3",{exact:true})).toBeVisible();
  await expect(page.getByText("Accepted, not reported yet: 0",{exact:true})).toBeVisible();
  // Three emails within the stand-in's allowance: rated, at no cost.
  await expect(page.getByText(/· sent · Cost: 0 PAU/).first()).toBeVisible();
  // The recurring fee, as the hub gave it.
  const fee=page.getByTestId("subscription-fee");
  await expect(fee.getByText("Monthly fee: 2,900 PAU",{exact:true})).toBeVisible();
  await expect(fee.getByText("Charged so far in this period: 0 PAU",{exact:true})).toBeVisible();

  // With a second service, usage says whose it is, in quantity only.
  await expect(page.getByTestId("usage-by-service")).toHaveCount(0);
  await button(page,"Services section").click();
  await field(page,"Service name").fill("Mobile app");
  await button(page,"Add service").click();
  await expect(page.locator('[data-testid^="service-"]').filter({hasText:"Mobile app"})).toBeVisible();
  await button(page,"Subscription section").click();
  const byService=page.getByTestId("usage-by-service");
  await expect(byService.getByText("Contoso Marketplace: 3",{exact:true})).toBeVisible();
  await expect(byService.getByText("Mobile app: 0",{exact:true})).toBeVisible();
  expect(seen.problems).toEqual([]);
  expect(seen.refused.filter(x=>!x.endsWith("/api/admin/auth/me")&&!x.includes("/verify"))).toEqual([]);
});

test("a suspended subscription refuses new mail and the portal says why",async({page})=>{
  expect(hub<{webhook:number}>("/test/event",{subscriptionId:subscription,action:"suspend"}).webhook).toBe(200);
  expect(send("order-3",["fourth@example.org"])).toEqual(["403",'{"code":"subscription_inactive"}']);
  expect(bought().units).toBe(3);

  await signInWithMicrosoft(page);
  await button(page,"Subscription section").click();
  await expect(page.getByText("Status: Suspended",{exact:true})).toBeVisible();
  await expect(page.getByText("Sending is stopped. You can still sign in, read and receive.",{exact:false})).toBeVisible();
});

test.describe("the operator",()=>{
  test.use({storageState:platformSession});

  test("sees the subscription, its state and that nothing waits to be reported",async({page})=>{
    await page.goto("/");
    await button(page,"Marketplace section").click();
    await expect(page.getByText("Contoso Marketplace",{exact:false}).first()).toBeVisible();
    await expect(page.getByText(subscription,{exact:true})).toBeVisible();
    await expect(page.getByText("Status: Suspended",{exact:false}).first()).toBeVisible();
  });
});
