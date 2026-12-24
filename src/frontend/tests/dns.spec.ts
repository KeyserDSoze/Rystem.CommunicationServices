import {expect,test,type Page} from "@playwright/test";
import {dkimName,dkimValue,dmarcValue,include,mockApi,name,openSetup,problem,published,spfValue,txtName,txtValue} from "./dns-mock";

test.use({permissions:["clipboard-read","clipboard-write"]});

const card=(page:Page,purpose:string)=>page.getByTestId("dns-record-"+purpose);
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
  await expect(card(page,"ownership")).toContainText("Required");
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
  await expect(card(page,"spf")).toContainText("Recommended");
  await expect(card(page,"spf")).toContainText("Do not add a second SPF record");
  await expect(card(page,"spf")).toContainText(existing);
  expect(await copied(page,"spf","Value")).toBe(merged);
  await expect(card(page,"spf").getByText(spfValue,{exact:true})).toHaveCount(0);

  // A published policy is kept, and ours is not offered instead of it.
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
