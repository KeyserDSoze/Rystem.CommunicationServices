import {expect,test,type Page} from "@playwright/test";
import {platformSession,publish,published} from "./stack";
import {button,copied,field,firstAccess,secretValue,watch} from "./support";

const domain="rystem-apply.org",existingSpf="v=spf1 include:_spf.google.com ~all",include="spf.mail.example.test";
const zone="/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/local/providers/Microsoft.Network/dnsZones/"+domain;
const card=(page:Page,purpose:string)=>page.getByTestId("dns-record-"+purpose);
const apply=(page:Page)=>page.getByTestId("dns-apply");

test.use({storageState:platformSession});

// Preview and apply against the real backend and its provisioning worker. Azure is replaced by the
// stack's labelled simulator, which writes the records the DNS stub answers.
test("an organization connects its zone and the platform publishes the records",async({page,browser})=>{
  await page.goto("/");
  await button(page,"Organizations section").click();
  const temporary=secretValue();
  await field(page,"Organization name").fill("Initech");
  await field(page,"Initial administrator username").fill("owner");
  await field(page,"Temporary password").fill(temporary);
  await field(page,"Confirm temporary password").fill(temporary);
  await button(page,"Create organization").click();
  const organization=await copied(page,"New organization ID");
  await button(page,"Platform DNS zones section").click();
  await field(page,"Zone resource ID").fill(zone);
  await button(page,"Initech").click();
  await button(page,"Assign zone").click();
  await expect(page.getByTestId("dns-zone-grant").filter({hasText:domain})).toContainText("Initech");

  const own=await browser.newContext({storageState:{cookies:[],origins:[]}});
  const member=await own.newPage();
  const seen=await watch(member);
  await firstAccess(member,"owner",temporary,organization);
  await button(member,"Delivery section").click();
  await button(member,"Platform relay").click();
  await button(member,"Save delivery settings").click();
  await expect(member.getByText("Delivery settings saved.")).toBeVisible();

  // A zone can be connected only for a domain the organization has added.
  await button(member,"Domains section").click();
  await field(member,"Domain name").fill(domain);
  await button(member,"Register domain").click();
  await expect(member.getByText(domain,{exact:true})).toBeVisible();

  await button(member,"DNS connections section").click();
  await expect(member.getByTestId("dns-simulated")).toContainText("Simulated provider");
  await field(member,"Zone resource ID").fill(zone);
  await member.getByRole("button",{name:/I allow the platform to create and change TXT and MX records/}).click();
  await button(member,"Connect zone").click();
  await expect(member.getByTestId("dns-connection")).toContainText("Working");

  // The domain already sends through another service.
  publish(domain,existingSpf);
  await button(member,"Domains section").click();
  await button(member,"Set up domain").click();
  await expect(apply(member)).toContainText("Simulated provider");
  // First the proof of ownership; the sending records are offered once the domain is verified.
  await button(member,"Preview changes in Azure DNS").click();
  await expect(apply(member)).toContainText("Will be created");
  // A preview writes nothing.
  expect(published("_rystem-verification."+domain)).toEqual([]);
  await button(member,"Confirm and apply").click();
  await expect(apply(member)).toContainText("Changes applied");
  // Checked again without being asked: the domain is verified from the record the platform wrote.
  await expect(member.getByTestId("setup-step-ownership")).toContainText("Done");

  await button(member,"Preview changes in Azure DNS").click();
  await expect(apply(member)).toContainText("Will replace an existing value");
  await expect(apply(member)).toContainText(existingSpf);
  expect(published("_dmarc."+domain)).toEqual([]);
  expect(published(domain)).toEqual([existingSpf]);
  await member.getByRole("button",{name:/Replace the existing value of SPF/}).click();
  await button(member,"Confirm and apply").click();
  await expect(apply(member)).toContainText("Changes applied");
  await expect(apply(member)).toContainText("Previous value");
  expect(published(domain)).toEqual(["v=spf1 include:_spf.google.com include:"+include+" ~all"]);
  expect(published("_dmarc."+domain)).toHaveLength(1);
  await expect(card(member,"spf")).toContainText("Published");

  await button(member,"Create DKIM key").click();
  await expect(card(member,"dkim")).toBeVisible();
  await button(member,"Preview changes in Azure DNS").click();
  await expect(apply(member)).toContainText("Already correct");
  await button(member,"Confirm and apply").click();
  await expect(apply(member)).toContainText("Changes applied");
  await expect(card(member,"dkim")).toContainText("Published");
  await button(member,"Turn on DKIM signing").click();
  await expect(member.getByTestId("setup-step-activate")).toContainText("Done");
  for(const purpose of ["ownership","dkim","spf","dmarc"])await expect(card(member,purpose)).toContainText("Published");
  expect(seen.problems).toEqual([]);
  expect(seen.refused).toEqual(["401 GET /api/admin/auth/me","401 POST /api/admin/auth/login"]);
  await own.close();
});
