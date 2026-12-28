import {expect,test} from "@playwright/test";
import {platformSession,receiver} from "./stack";
import {button,copied,field,watch} from "./support";

// 003: an organization's application is told what happens to its mail, by signed webhooks that the real dispatcher
// sends to a lab application, which checks each one with the script a customer can copy.
test.use({storageState:platformSession});

interface Received {path:string;id:string;type:string;refused:string|null;answered:number;body:unknown}
const received=()=>receiver<Received[]>("GET","/test/requests");
const address="Address that receives notifications (HTTPS)";

test("an application is told what happens to each message by signed webhooks",async({page})=>{
  test.setTimeout(240000);
  const seen=await watch(page);
  await page.goto("/");
  await button(page,"Webhooks section").click();
  await expect(page.getByText("No webhooks yet.",{exact:true})).toBeVisible();

  // An address inside the deployment is refused.
  await button(page,"New webhook").click();
  await field(page,address).fill("https://id.rystem-e2e-bounce.org:8443/hook");
  await button(page,"Add webhook").click();
  await expect(page.getByRole("alert").filter({hasText:"This address is not allowed."})).toBeVisible();

  await field(page,address).fill("https://hooks.rystem.test:8443/hook");
  await button(page,"Add webhook").click();
  const secret=await copied(page,"Signing secret");
  expect(secret).toMatch(/^whsec_[A-Za-z0-9+/]{43}=$/);
  receiver("PUT","/test/application",{secrets:[secret]});
  await button(page,"Hide credential permanently").click();
  await expect(page.getByText("Not active yet",{exact:false})).toBeVisible();
  await expect(page.getByText(secret,{exact:false})).toHaveCount(0);

  await button(page,"Send test").click();
  await expect.poll(()=>received().length,{timeout:60000}).toBe(1);
  expect(received()[0]).toMatchObject({path:"/hook",type:"webhook.test",refused:null,answered:200});
  await expect(async()=>{
    await button(page,"Refresh webhooks").click();
    await expect(page.getByText("Active",{exact:true})).toBeVisible({timeout:3000});
  }).toPass({timeout:60000});

  const sendTest=async(to:string)=>{
    await button(page,"Messages section").click();
    await field(page,"Send to").fill(to);
    await page.getByTestId("test-form").getByRole("button",{name:"Send test email",exact:true}).click();
    await expect(page.getByTestId("test-status")).toContainText("Accepted by the mail relay",{timeout:60000});
  };
  const relayed=()=>received().filter(x=>x.type==="email.relayed");
  await sendTest("told@example.org");
  await expect.poll(()=>relayed().length,{timeout:60000}).toBe(1);
  expect(received().every(x=>x.refused===null)).toBe(true);
  // The address of the recipient was not asked for.
  expect(JSON.stringify(received())).not.toContain("told@example.org");

  // An application that fails once gets the same event again a few seconds later.
  receiver("PUT","/test/application",{status:500,times:1});
  await sendTest("again@example.org");
  const retried=()=>{
    const all=received(),failed=all.find(x=>x.answered===500);
    return failed?all.filter(x=>x.id===failed.id).map(x=>x.answered):[];
  };
  await expect.poll(retried,{timeout:60000}).toEqual([500,200]);
  await expect.poll(()=>relayed().length,{timeout:60000}).toBeGreaterThanOrEqual(2);

  await button(page,"Webhooks section").click();
  await button(page,"Deliveries").click();
  await expect(page.getByText("Answered with an error (HTTP 500)",{exact:false})).toBeVisible();
  const before=received().length;
  await button(page,"Send again").first().click();
  await expect(page.getByText("Queued to be sent again.",{exact:true})).toBeVisible();
  await expect.poll(()=>received().length,{timeout:60000}).toBe(before+1);
  const repeated=received().at(-1)!;
  expect(repeated.refused).toBeNull();
  expect(received().slice(0,-1).some(x=>x.id===repeated.id)).toBe(true);

  await button(page,"Delete webhook").click();
  await button(page,"Confirm deletion").click();
  await expect(page.getByText("No webhooks yet.",{exact:true})).toBeVisible();

  expect(seen.problems).toEqual([]);
  expect(seen.refused.filter(x=>!x.endsWith("/api/admin/auth/me"))).toEqual([expect.stringMatching(/^400 POST .*\/webhooks$/)]);
});
