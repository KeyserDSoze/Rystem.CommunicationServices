import {expect,test} from "@playwright/test";
import {execFileSync} from "node:child_process";
import {info,platformSession,state} from "./stack";
import {button,copied,field,firstAccess,type Resources,secretValue,setUpSending,watch} from "./support";

// 015: an organization is held to its allowance, then paused and released by the operator, against the real backend.
test.use({storageState:platformSession});

/** An application sends to one recipient through the public API with its key: the status and the answer. */
function send(application:Resources,idempotency:string):[string,string]{
  const [answer,status]=execFileSync("curl",["--silent","--show-error","--noproxy","*","--cacert",state+"/tls/ca.crt",
    "-H","Authorization: Bearer "+application.key,"-H","Idempotency-Key: "+idempotency,"-H","Content-Type: application/json",
    "--data-binary",JSON.stringify({senderId:application.senderId,from:application.sender,recipients:["customer@example.org"],
      subject:"Order",textBody:"Thank you."}),"--write-out","\n%{http_code}",`https://${info.host}:${info.apiPort}/api/email/messages`],
    {encoding:"utf8"}).split("\n");
  return [status,answer];
}

test("an organization is held to its limit, and paused and released by the operator",async({page,browser})=>{
  test.setTimeout(360000);
  await page.goto("/");
  await button(page,"Organizations section").click();
  const temporary=secretValue();
  await field(page,"Organization name").fill("Umbrella");
  await field(page,"Initial administrator username").fill("owner");
  await field(page,"Temporary password").fill(temporary);
  await field(page,"Confirm temporary password").fill(temporary);
  await button(page,"Create organization").click();
  const organization=await copied(page,"New organization ID");

  const own=await browser.newContext({storageState:{cookies:[],origins:[]}});
  const member=await own.newPage();
  const seen=await watch(member);
  await firstAccess(member,"owner",temporary,organization);
  const application=await setUpSending(member,"rystem-e2e-umbrella.org","Umbrella");
  await button(member,"Delivery section").click();
  await button(member,"Platform relay").click();
  await button(member,"Save delivery settings").click();
  await expect(member.getByText("Delivery settings saved.",{exact:true})).toBeVisible();

  // A new organization starts with the small allowance; the operator gives this one two recipients an hour.
  await button(page,"Platform sending section").click();
  const card=page.locator('[data-testid^="sending-org-"]').filter({hasText:"Umbrella"});
  await expect(card).toContainText("Starting level");
  await expect(card).toContainText("Last hour: 0 of 100 recipients (0%)");
  const limit=async(perHour:string)=>{
    await card.getByRole("button",{name:"Change limits",exact:true}).click();
    await card.getByLabel("Own limit per hour",{exact:true}).fill(perHour);
    await card.getByRole("button",{name:"Save limits",exact:true}).click();
    await expect(card).toContainText("of "+perHour+" recipients");
  };
  await limit("2");

  expect(send(application,"first")[0]).toBe("202");
  expect(send(application,"second")[0]).toBe("202");
  const [status,answer]=send(application,"third");
  expect(status).toBe("429");
  expect(JSON.parse(answer)).toMatchObject({code:"sending_limit_reached",window:"hour"});
  // A repeat of an accepted request is answered as before.
  expect(send(application,"second")[0]).toBe("202");
  await button(member,"Sending limits section").click();
  await expect(member.getByText("Last hour: 2 of 2 recipients (100%)",{exact:true})).toBeVisible();

  await card.getByRole("button",{name:"Pause sending",exact:true}).click();
  await card.getByLabel("Reason shown to the customer",{exact:true}).fill("Complaints received");
  await card.getByRole("button",{name:"Pause now",exact:true}).click();
  await expect(card).toContainText("Paused by the operator");
  expect(send(application,"while-paused")).toEqual(["403",'{"code":"sending_paused"}']);
  await member.reload();
  await expect(member.getByText("Sending is paused for your organization.",{exact:false})).toBeVisible();
  await button(member,"See why sending is paused").click();
  await expect(member.getByText("The operator paused sending: Complaints received",{exact:true})).toBeVisible();

  await card.getByLabel("Why release it",{exact:true}).fill("Reviewed with the customer");
  await card.getByRole("button",{name:"Release the pause",exact:true}).click();
  await expect(card).not.toContainText("Paused by the operator");
  await limit("10");
  expect(send(application,"after-release")[0]).toBe("202");
  await member.reload();
  await expect(button(member,"Sign out")).toBeVisible();
  await expect(member.getByText("Sending is paused for your organization.",{exact:false})).toHaveCount(0);

  expect(seen.problems).toEqual([]);
  expect(seen.refused.filter(x=>!x.endsWith("/api/admin/auth/me")&&!x.endsWith("/api/admin/auth/login")&&!x.includes("/verify"))).toEqual([]);
  await own.close();
});
