import {expect,test,type Page} from "@playwright/test";
import {execFileSync} from "node:child_process";
import {info,platformSession,state} from "./stack";
import {button,copied,field,firstAccess,type Resources,secretValue,setUpSending,watch} from "./support";

// 014: one organization with two services, each with its own domain, sender and key, against the real backend.
test.use({storageState:platformSession});

/** An application sends through the public API with its key: the status and the answer. */
function send(application:Resources,idempotency:string,from:Resources=application):[string,string]{
  const [answer,status]=execFileSync("curl",["--silent","--show-error","--noproxy","*","--cacert",state+"/tls/ca.crt",
    "-H","Authorization: Bearer "+application.key,"-H","Idempotency-Key: "+idempotency,"-H","Content-Type: application/json",
    "--data-binary",JSON.stringify({senderId:from.senderId,from:from.sender,recipients:["customer@example.org"],subject:"Order",
      textBody:"Thank you."}),"--write-out","\n%{http_code}",`https://${info.host}:${info.apiPort}/api/email/messages`],
    {encoding:"utf8"}).split("\n");
  return [status,answer];
}
const accepted=(application:Resources,idempotency:string)=>{
  const [status,answer]=send(application,idempotency);
  expect(status,idempotency).toBe("202");
  return (JSON.parse(answer) as {messageId:string}).messageId;
};
const choice=(page:Page,name:string)=>page.getByRole("group",{name:"Service",exact:true}).getByRole("button",{name,exact:true});
const card=(page:Page,name:string)=>page.locator('[data-testid^="service-"]').filter({hasText:name});

test("two services of one organization have their own domains, senders, keys and messages",async({page,browser})=>{
  test.setTimeout(360000);
  await page.goto("/");
  await button(page,"Organizations section").click();
  const temporary=secretValue();
  await field(page,"Organization name").fill("Initech");
  await field(page,"Initial administrator username").fill("owner");
  await field(page,"Temporary password").fill(temporary);
  await field(page,"Confirm temporary password").fill(temporary);
  await button(page,"Create organization").click();
  const organization=await copied(page,"New organization ID");

  const own=await browser.newContext({storageState:{cookies:[],origins:[]}});
  const member=await own.newPage();
  const seen=await watch(member);
  await firstAccess(member,"owner",temporary,organization);

  // With the one service every organization has, nothing is asked and nothing is said about services.
  const shop=await setUpSending(member,"rystem-e2e-initech.org","Initech");
  await expect(member.getByRole("group",{name:"Service",exact:true})).toHaveCount(0);
  await button(member,"Delivery section").click();
  await button(member,"Platform relay").click();
  await button(member,"Save delivery settings").click();
  await expect(member.getByText("Delivery settings saved.",{exact:true})).toBeVisible();

  await button(member,"Services section").click();
  await field(member,"Service name").fill("Mobile app");
  await button(member,"Add service").click();
  await expect(card(member,"Mobile app")).toBeVisible();

  await button(member,"Domains section").click();
  await choice(member,"Mobile app").click();
  await expect(member.getByText(shop.domain,{exact:true})).toHaveCount(0);
  const app=await setUpSending(member,"rystem-e2e-initech-app.org","Initech app");

  // Each key sends from its own service's sender and from no other.
  const first=accepted(shop,"shop-1"),second=accepted(app,"app-1");
  expect(send(app,"borrowed-by-app",shop)[0]).toBe("403");
  expect(send(shop,"borrowed-by-shop",app)[0]).toBe("403");

  const listed=(id:string)=>member.getByTestId("message-"+id);
  await button(member,"Messages section").click();
  await expect(listed(second)).toBeVisible();
  await expect(listed(first)).toHaveCount(0);
  await choice(member,"Initech").click();
  await expect(listed(first)).toBeVisible();
  await expect(listed(second)).toHaveCount(0);
  await choice(member,"All services").click();
  await expect(listed(first)).toContainText("Service: Initech");
  await expect(listed(second)).toContainText("Service: Mobile app");

  await button(member,"Services section").click();
  const mobile=card(member,"Mobile app");
  await mobile.getByRole("button",{name:"Archive",exact:true}).click();
  await expect(mobile.getByText("Active API keys: 1. Applications using them will be refused.",{exact:true})).toBeVisible();
  await mobile.getByRole("button",{name:"Archive service",exact:true}).click();
  await expect(mobile.getByText("Archived",{exact:true})).toBeVisible();
  expect(send(app,"app-2")).toEqual(["403",'{"code":"service_archived"}']);
  accepted(shop,"shop-2");
  await mobile.getByRole("button",{name:"Restore",exact:true}).click();
  await expect(mobile.getByText("Archived",{exact:true})).toHaveCount(0);
  accepted(app,"app-2");

  expect(seen.problems).toEqual([]);
  expect(seen.refused.filter(x=>!x.endsWith("/api/admin/auth/me")&&!x.endsWith("/api/admin/auth/login")&&!x.includes("/verify"))).toEqual([]);
  await own.close();
});
