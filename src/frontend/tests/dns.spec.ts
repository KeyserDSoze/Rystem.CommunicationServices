import {expect,test,type Page} from "@playwright/test";
import {dkimName,dkimValue,dmarcValue,include,mockApi,name,openSetup,problem,published,spfValue,txtName,txtValue} from "./dns-mock";

test.use({permissions:["clipboard-read","clipboard-write"]});

const card=(page:Page,purpose:string)=>page.getByTestId("dns-record-"+purpose);
// A record that is already correct is collapsed until asked for.
const expand=(page:Page,purpose:string)=>card(page,purpose).getByRole("button",{name:/^Show record/}).click();
async function copied(page:Page,purpose:string,label:string){
  await card(page,purpose).getByRole("button",{name:"Copy "+label,exact:true}).click();
  return page.evaluate(()=>navigator.clipboard.readText());
}

test("each record shows what to create with copy buttons, its status and what to do",async({page})=>{
  const existing="v=spf1 include:_spf.google.com ~all",merged="v=spf1 include:_spf.google.com include:"+include+" ~all";
  const api=mockApi({checks:{ownership:published(txtValue),dkim:problem("different","value_mismatch",["v=DKIM1; p=old"]),
    spf:problem("different","spf_include_missing",[existing],merged),dmarc:published("v=DMARC1; p=reject")}});
  await api.attach(page);
  await openSetup(page);

  await expect(card(page,"ownership")).toContainText("Published");
  await expect(card(page,"ownership")).toContainText("Required to send");
  await expand(page,"ownership");
  expect(await copied(page,"ownership","Name (host)")).toBe("_rystem-verification.mail");
  expect(await copied(page,"ownership","Full name")).toBe(txtName);
  expect(await copied(page,"ownership","Type")).toBe("TXT");
  expect(await copied(page,"ownership","Value")).toBe(txtValue);
  expect(await copied(page,"ownership","TTL (seconds)")).toBe("3600");

  await expect(card(page,"dkim")).toContainText("Wrong value");
  await expect(card(page,"dkim")).toContainText("Replace it with the value below");
  await expect(card(page,"dkim")).toContainText("v=DKIM1; p=old");
  expect(await copied(page,"dkim","Full name")).toBe(dkimName);
  expect(await copied(page,"dkim","Value")).toBe(dkimValue);

  // An existing SPF record is extended, never doubled.
  await expect(card(page,"spf")).toContainText("Needed to be trusted");
  await expect(card(page,"spf")).toContainText("Do not add a second SPF record");
  await expect(card(page,"spf")).toContainText(existing);
  expect(await copied(page,"spf","Value")).toBe(merged);
  await expect(card(page,"spf").getByText(spfValue,{exact:true})).toHaveCount(0);

  // A published policy is kept, and ours is not offered instead of it.
  await expand(page,"dmarc");
  await expect(card(page,"dmarc")).toContainText("We keep it as it is");
  expect(await copied(page,"dmarc","Value")).toBe("v=DMARC1; p=reject");
  await expect(card(page,"dmarc").getByText(dmarcValue,{exact:true})).toHaveCount(0);
});

test("check again updates statuses and the time, and says when to retry if checked too often",async({page})=>{
  const api=mockApi();
  await api.attach(page);
  await openSetup(page);
  await expect(card(page,"ownership")).toContainText("Not found");
  await expect(card(page,"ownership")).toContainText("Create it with the name, type and value below");
  await expect(page.getByTestId("dns-checked-at")).toContainText("Last checked:");

  api.state.checks={ownership:published(txtValue)};
  await page.getByRole("button",{name:"Check again",exact:true}).click();
  await expect(card(page,"ownership")).toContainText("Published");

  api.state.throttled=true;
  await page.getByRole("button",{name:"Check again",exact:true}).click();
  await expect(page.getByTestId("dns-check-problem")).toContainText("Try again in 60 seconds");
  // The last results stay on screen.
  await expect(card(page,"ownership")).toContainText("Published");
});

test("each kind of mistake has its own remedy",async({page})=>{
  const api=mockApi({checks:{ownership:problem("missing","name_doubled",[txtValue]),dkim:problem("different","quoted_value",["\""+dkimValue+"\""]),
    spf:problem("conflict","multiple_records",["v=spf1 mx ~all","v=spf1 a ~all"],"v=spf1 mx a include:"+include+" ~all"),
    dmarc:problem("unavailable","dns_unavailable")}});
  await api.attach(page);
  await openSetup(page);
  await expect(card(page,"ownership")).toContainText("the domain written twice");
  await expect(card(page,"dkim")).toContainText("Remove the quotes");
  await expect(card(page,"spf")).toContainText("Delete them all and publish only the combined value");
  expect(await copied(page,"spf","Value")).toBe("v=spf1 mx a include:"+include+" ~all");
  await expect(card(page,"dmarc")).toContainText("Could not check");
  await expect(card(page,"dmarc")).toContainText("do not change records because of this");
});

test("an SPF record that cannot be merged safely is never replaced by a new one",async({page})=>{
  const api=mockApi({checks:{spf:problem("conflict","spf_redirect",["v=spf1 redirect=_spf.acme.org"])}});
  await api.attach(page);
  await openSetup(page);
  await expect(card(page,"spf")).toContainText("Do not add a second SPF record");
  await expect(card(page,"spf").getByRole("button",{name:"Copy Value",exact:true})).toHaveCount(0);
  expect(await copied(page,"spf","Text to add to your SPF record")).toBe("include:"+include);
});

test("the SPF include of an own relay is entered on the SPF record",async({page})=>{
  const api=mockApi({transport:"tenant_relay",spfInclude:null});
  await api.attach(page);
  await openSetup(page);
  await expect(card(page,"spf")).toContainText("Value not available yet");
  await expect(card(page,"spf").getByRole("button",{name:"Copy Value",exact:true})).toHaveCount(0);
  await page.getByLabel("SPF include of your relay provider",{exact:true}).fill("include:spf.provider.net");
  await page.getByRole("button",{name:"Save SPF include",exact:true}).click();
  await expect.poll(async()=>card(page,"spf").getByText("v=spf1 include:spf.provider.net ~all",{exact:true}).count()).toBe(1);
  expect(api.state.settings).toEqual(["include:spf.provider.net"]);
});

test("the screen asks for a delivery method before SPF and reports an unknown platform value",async({page})=>{
  const api=mockApi({transport:null,spfInclude:null});
  await api.attach(page);
  await openSetup(page);
  await expect(card(page,"spf")).toContainText("Choose how email is sent first");
  await page.getByRole("button",{name:"Back to domains",exact:true}).click();
  api.state.transport="platform_relay";
  await page.getByRole("button",{name:"Set up domain",exact:true}).click();
  await expect(card(page,"spf")).toContainText("Ask the platform operator");
  await expect(page.getByText(name,{exact:false}).first()).toBeVisible();
});

const order=(page:Page)=>page.locator('[data-testid^="dns-record-"]').evaluateAll(cards=>cards.map(x=>x.getAttribute("data-testid")!.slice("dns-record-".length)));

test("records with problems come first and correct ones are collapsed",async({page})=>{
  const api=mockApi({checks:{ownership:published(txtValue),dkim:published(dkimValue),dmarc:published(dmarcValue)}});
  await api.attach(page);
  await openSetup(page);
  await expect(card(page,"spf")).toContainText("Not found");
  expect(await order(page)).toEqual(["spf","ownership","dkim","dmarc"]);
  // A record to fix is open; a correct one shows its status only.
  await expect(card(page,"spf").getByRole("button",{name:"Copy Value",exact:true})).toBeVisible();
  await expect(card(page,"spf").getByRole("button",{name:/record/})).toHaveCount(0);
  await expect(card(page,"ownership")).toContainText("Published");
  await expect(card(page,"ownership").getByRole("button",{name:"Copy Value",exact:true})).toHaveCount(0);
  const toggle=card(page,"ownership").getByRole("button",{name:/^Show record/});
  await expect(toggle).toHaveAttribute("aria-expanded","false");
  await toggle.click();
  await expect(card(page,"ownership").getByRole("button",{name:"Copy Value",exact:true})).toBeVisible();
  const hide=card(page,"ownership").getByRole("button",{name:/^Hide record/});
  await expect(hide).toHaveAttribute("aria-expanded","true");
  await hide.click();
  await expect(card(page,"ownership").getByRole("button",{name:"Copy Value",exact:true})).toHaveCount(0);
});

test("each value has its copy button beside it",async({page})=>{
  const api=mockApi();
  await api.attach(page);
  await openSetup(page);
  const record=card(page,"ownership");
  // Measure once the first check is on screen.
  await expect(record).toContainText("Not found");
  const value=(await record.getByText(txtValue,{exact:true}).boundingBox())!;
  const copy=(await record.getByRole("button",{name:"Copy Value",exact:true}).boundingBox())!;
  expect(copy.x-(value.x+value.width)).toBeLessThan(24);
  expect(copy.x).toBeGreaterThanOrEqual(value.x+value.width-1);
  expect(Math.abs(copy.y-value.y)).toBeLessThan(24);
});

const found=(type:string,recordName:string,state:string,observed:string[]=[])=>({name:recordName,type,state,observed,
  since:"2026-12-24T10:00:00Z",checkedAt:"2026-12-24T16:00:00Z"});

test("records changed outside the portal are pointed out with what to do",async({page})=>{
  const api=mockApi({drift:{checkedAt:"2026-12-24T16:00:00Z",failure:null,records:[
    found("TXT",name,"changed",["v=spf1 -all"]),found("TXT","_dmarc."+name,"missing"),found("TXT",txtName,"not_published",[txtValue])]}});
  await api.attach(page);
  await openSetup(page);
  const warning=page.getByTestId("dns-drift");
  await expect(warning).toContainText("Changed outside the portal");
  await expect(warning).toContainText("The portal never changes them by itself");
  await expect(warning).toContainText("v=spf1 -all");
  await expect(warning).toContainText("no longer in your DNS zone");
  await expect(warning).toContainText("public DNS does not answer");
  await expect(warning).toContainText("_dmarc."+name);
});

test("a zone that could not be read is said, and nothing is shown when all is well",async({page})=>{
  const api=mockApi({drift:{checkedAt:"2026-12-24T16:00:00Z",failure:"unauthorized",records:[]}});
  await api.attach(page);
  await openSetup(page);
  await expect(page.getByTestId("dns-drift")).toContainText("could not read your zone");
  api.state.drift={checkedAt:"2026-12-24T17:00:00Z",failure:null,records:[]};
  await page.getByRole("button",{name:/Check again/}).first().click();
  await expect(page.getByTestId("dns-drift")).toHaveCount(0);
});

test("the warning about outside changes is in Italian too",async({page})=>{
  const api=mockApi({drift:{checkedAt:"2026-12-24T16:00:00Z",failure:null,records:[found("TXT",name,"changed",["v=spf1 -all"])]}});
  await api.attach(page);
  await openSetup(page,"it");
  await expect(page.getByTestId("dns-drift")).toContainText("Modificati fuori dal portale");
});

test("the servers of mail programs are shown as optional service records, part by part",async({page})=>{
  const api=mockApi({services:true});
  await api.attach(page);
  await openSetup(page);

  const record=card(page,"client_discovery").filter({hasText:"_imaps"});
  await expect(record).toContainText("Mail program setup (_imaps)");
  await expect(record).toContainText("Optional");
  await expect(record).toContainText("Lets mail programs find the server from the email address.");
  await expect(card(page,"client_discovery")).toHaveCount(2);
  const part=async(label:string)=>{
    await record.getByRole("button",{name:"Copy "+label,exact:true}).click();
    return page.evaluate(()=>navigator.clipboard.readText());
  };
  expect([await part("Type"),await part("Name (host)"),await part("Priority"),await part("Weight"),await part("Port"),await part("Target server")])
    .toEqual(["SRV","_imaps._tcp.mail","0","1","993","imap.platform.test"]);
  // Nothing waits for them: they are not listed as missing.
  await expect(page.getByTestId("dns-summary")).not.toContainText("SRV");
});
