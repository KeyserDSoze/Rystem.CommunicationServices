import {expect,test,type Page} from "@playwright/test";
import {platformSession,publish,unpublish} from "./stack";
import {button,copied,field,firstAccess,secretValue,watch} from "./support";

const domain="rystem-guided.org",existingSpf="v=spf1 include:_spf.google.com ~all",include="spf.mail.example.test";
const card=(page:Page,purpose:string)=>page.getByTestId("dns-record-"+purpose);
const step=(page:Page,id:string)=>page.getByTestId("setup-step-"+id);
// Records are copied from the screen, as an administrator does.
async function copiedFrom(page:Page,purpose:string,label:string){
  await page.evaluate(()=>navigator.clipboard.writeText(""));
  await card(page,purpose).getByRole("button",{name:"Copy "+label,exact:true}).click();
  await expect.poll(()=>page.evaluate(()=>navigator.clipboard.readText())).not.toBe("");
  return page.evaluate(()=>navigator.clipboard.readText());
}

test.use({storageState:platformSession});

// The whole guided setup against the real backend and the records of the DNS stub. It stays within
// the ten DNS attempts an organization has each minute.
test("a new organization follows the guided setup of its domain to ready to send",async({page,browser})=>{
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
  await button(member,"Delivery section").click();
  await button(member,"Load delivery settings").click();
  await button(member,"Platform relay").click();
  await button(member,"Save delivery settings").click();
  await expect(member.getByText("Delivery settings saved.")).toBeVisible();

  await button(member,"Domains section").click();
  await field(member,"Domain name").fill(domain);
  await button(member,"Register domain").click();
  await button(member,"Set up domain").click();
  await expect(card(member,"ownership")).toContainText("Not found");
  await expect(step(member,"ownership")).toContainText("Current step");

  publish(await copiedFrom(member,"ownership","Full name"),await copiedFrom(member,"ownership","Value"));
  await button(member,"Check again").click();
  await expect(step(member,"ownership")).toContainText("Done");
  await button(member,"Create DKIM key").click();
  await expect(card(member,"dkim")).toBeVisible();

  // The domain already sends through another service.
  publish(domain,existingSpf);
  publish(await copiedFrom(member,"dkim","Full name"),await copiedFrom(member,"dkim","Value"));
  await button(member,"Check again").click();
  await expect(card(member,"dkim")).toContainText("Published");
  await expect(card(member,"spf")).toContainText("Wrong value");
  await expect(card(member,"spf")).toContainText("Do not add a second SPF record");
  await expect(card(member,"dmarc")).toContainText("Not found");
  // The required records are there; SPF and DMARC are still open, and the step says so.
  await expect(step(member,"records")).toContainText("To complete: SPF, DMARC");
  await expect(member.getByTestId("dns-summary")).toContainText("Still missing: SPF, DMARC");
  const merged=await copiedFrom(member,"spf","Value");
  expect(merged).toBe("v=spf1 include:_spf.google.com include:"+include+" ~all");
  unpublish(domain);
  publish(domain,merged);
  publish(await copiedFrom(member,"dmarc","Full name"),await copiedFrom(member,"dmarc","Value"));

  await button(member,"Turn on DKIM signing").click();
  await expect(step(member,"activate")).toContainText("Done");
  await button(member,"Open Senders").click();
  await button(member,"Load senders").click();
  await button(member,domain).click();
  await field(member,"Sender address").fill("hello@"+domain);
  await button(member,"Create sender").click();
  await expect(member.getByText("hello@"+domain,{exact:true})).toBeVisible();

  await button(member,"Domains section").click();
  await button(member,"Load domains").click();
  await button(member,"Set up domain").click();
  for(const purpose of ["ownership","dkim","spf","dmarc"])await expect(card(member,purpose)).toContainText("Published");
  await expect(member.getByTestId("setup-ready")).toContainText("Ready to send");
  await expect(step(member,"records")).toContainText("Done");
  await expect(member.getByTestId("dns-summary")).toContainText("All DNS records are published");
  expect(seen.problems).toEqual([]);
  expect(seen.refused).toEqual(["401 GET /api/admin/auth/me","401 POST /api/admin/auth/login"]);
  await own.close();
});
