import {expect,test,type Page} from "@playwright/test";
import {dkimValue,mockApi,openSetup,published,section,spfValue,dmarcValue,txtValue,include} from "./dns-mock";

const step=(page:Page,id:string)=>page.getByTestId("setup-step-"+id);
const all={ownership:published(txtValue),dkim:published(dkimValue),spf:published(spfValue),dmarc:published(dmarcValue)};

test("the steps follow the server state from ownership to ready to send",async({page})=>{
  const api=mockApi({verified:false,key:null});
  await api.attach(page);
  await openSetup(page);
  await expect(step(page,"ownership")).toContainText("Current step");
  for(const id of ["key","records","activate","sender","ready"])await expect(step(page,id)).toContainText("Blocked");

  // Checking a published ownership record records the proof with the existing verification.
  api.state.checks={ownership:published(txtValue)};
  await page.getByRole("button",{name:"Check again",exact:true}).click();
  await expect(step(page,"ownership")).toContainText("Done");
  await expect(step(page,"key")).toContainText("Current step");
  expect(api.state.calls.filter(x=>x.endsWith("/domains/33333333-3333-4333-8333-333333333333/verify")&&!x.endsWith("/dns/verify"))).toHaveLength(1);

  await page.getByRole("button",{name:"Create DKIM key",exact:true}).click();
  await expect(step(page,"key")).toContainText("Done");
  await expect(step(page,"records")).toContainText("Current step");
  await expect(page.getByTestId("dns-record-dkim")).toBeVisible();

  api.state.checks=all;
  await page.getByRole("button",{name:"Check again",exact:true}).click();
  await expect(step(page,"records")).toContainText("Done");
  await expect(step(page,"records")).not.toContainText("To complete");
  await expect(step(page,"activate")).toContainText("Current step");

  await page.getByRole("button",{name:"Turn on DKIM signing",exact:true}).click();
  await expect(step(page,"activate")).toContainText("Done");
  await expect(step(page,"sender")).toContainText("Current step");

  api.state.senders=1;
  await page.getByRole("button",{name:"Open Senders",exact:true}).click();
  await expect(page.getByRole("button",{name:"Load senders",exact:true})).toBeVisible();
  await section(page,"Domains section");
  await page.getByRole("button",{name:"Load domains",exact:true}).click();
  // Coming back resumes from what the server says.
  await page.getByRole("button",{name:"Set up domain",exact:true}).click();
  await expect(step(page,"ready")).toContainText("Done");
  await expect(page.getByTestId("setup-ready")).toContainText("Ready to send");
});

test("missing recommended records are not reported as done, and do not block sending",async({page})=>{
  const api=mockApi({key:"active",keyVerified:true,senders:1,checks:{ownership:published(txtValue),dkim:published(dkimValue)}});
  await api.attach(page);
  await openSetup(page);
  await expect(step(page,"records")).toContainText("To complete: SPF, DMARC");
  await expect(step(page,"records")).not.toContainText("Done");
  await expect(step(page,"ready")).toContainText("Done");
  await expect(page.getByTestId("setup-ready")).toContainText("Ready to send");

  const summary=page.getByTestId("dns-summary");
  await expect(summary).toContainText("Still missing: SPF, DMARC");
  await expect(summary).toContainText("Next: publish the SPF and DMARC records below");
  await expect(summary).toContainText("may mark it as spam or refuse it");
});

test("the summary names what is missing and offers the one next action",async({page})=>{
  const api=mockApi({keyVerified:true,checks:{ownership:published(txtValue),dkim:published(dkimValue)}});
  await api.attach(page);
  await openSetup(page);
  const summary=page.getByTestId("dns-summary");
  await expect(summary).toContainText("Still missing: SPF, DMARC, DKIM signing, sender address");
  await expect(summary).toContainText("Turn on signing");
  // One action, at the top; the steps only report.
  await expect(summary.getByRole("button",{name:"Turn on DKIM signing",exact:true})).toBeVisible();
  await expect(page.getByRole("button",{name:"Turn on DKIM signing",exact:true})).toHaveCount(1);
  await expect(step(page,"activate")).toContainText("Current step");
  await summary.getByRole("button",{name:"Turn on DKIM signing",exact:true}).click();
  await expect(summary.getByRole("button",{name:"Open Senders",exact:true})).toBeVisible();
  await expect(summary).toContainText("Still missing: SPF, DMARC, sender address");
});

test("with everything published the summary says so",async({page})=>{
  const api=mockApi({key:"active",keyVerified:true,senders:1,checks:all});
  await api.attach(page);
  await openSetup(page);
  await expect(step(page,"records")).toContainText("Done");
  await expect(page.getByTestId("dns-summary")).toContainText("All DNS records are published");
  await expect(page.getByTestId("dns-summary")).not.toContainText("Still missing");
});

test("an ownership record that disappeared after verification is still the next thing to fix",async({page})=>{
  const api=mockApi({key:"active",keyVerified:true,senders:1,checks:{dkim:published(dkimValue),spf:published(spfValue),dmarc:published(dmarcValue)}});
  await api.attach(page);
  await openSetup(page);
  const summary=page.getByTestId("dns-summary");
  await expect(summary).toContainText("Still missing: ownership record");
  await expect(summary).toContainText("Next: Add the ownership record below");
});

test("without a delivery method the domain is not ready and Delivery is one click away",async({page})=>{
  const api=mockApi({key:"active",keyVerified:true,senders:1,transport:null,spfInclude:null,checks:all});
  await api.attach(page);
  await openSetup(page);
  await expect(step(page,"ready")).toContainText("Current step");
  await page.getByRole("button",{name:"Open Delivery",exact:true}).first().click();
  await expect(page.getByRole("button",{name:"Load delivery settings",exact:true})).toBeVisible();
});

test("the screen is usable in Italian on a narrow screen",async({page})=>{
  await page.setViewportSize({width:360,height:740});
  const api=mockApi({checks:{ownership:published(txtValue),spf:{status:"different",reason:"spf_include_missing",
    observed:["v=spf1 include:_spf.google.com ~all"],suggestedValue:"v=spf1 include:_spf.google.com include:"+include+" ~all"}}});
  await api.attach(page);
  await openSetup(page,"it");
  await expect(step(page,"records")).toContainText("Passo attuale");
  await expect(page.getByTestId("dns-record-dkim")).toContainText("Non trovato");
  await expect(page.getByTestId("dns-record-spf")).toContainText("Non aggiungere un secondo record SPF");
  await expect(page.getByTestId("dns-record-dmarc").getByRole("button",{name:"Copia Valore",exact:true})).toBeVisible();
  await expect(page.getByRole("button",{name:"Controlla di nuovo",exact:true})).toBeVisible();
  // Nothing is wider than the screen.
  const overflow=await page.evaluate(()=>Array.from(document.querySelectorAll("body *"))
    .filter(element=>element.getBoundingClientRect().right>window.innerWidth+1).length);
  expect(overflow).toBe(0);
});
