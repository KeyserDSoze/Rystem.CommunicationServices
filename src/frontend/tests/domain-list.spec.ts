import {expect,test,type Page} from "@playwright/test";
import {domainId,mockApi,name,openSetup,published,section,txtName,txtValue} from "./dns-mock";

const button=(page:Page,label:string)=>page.getByRole("button",{name:label,exact:true});
const card=(page:Page)=>page.getByTestId("domain-"+domainId);
const advanced=(page:Page)=>card(page).getByRole("button",{name:/^Advanced/});
async function open(page:Page,overrides={}){
  const api=mockApi(overrides);
  await api.attach(page);
  await page.goto("/");
  await section(page,"Domains section");
  await expect(card(page)).toBeVisible();
  return api;
}

test("a domain card shows its status and one primary action; the rest is under Advanced",async({page})=>{
  const api=await open(page);
  await expect(card(page)).toContainText(name);
  await expect(card(page)).toContainText("Verified · Enabled");
  await expect(card(page).getByRole("button")).toHaveText(["Set up domain","Advanced"]);
  await expect(advanced(page)).toHaveAttribute("aria-expanded","false");
  for(const text of ["Manual DNS verification","DKIM keys",txtName])await expect(card(page)).not.toContainText(text);
  // Nothing hidden is fetched, and nothing asks DNS.
  expect(api.state.calls.filter(x=>x.includes("/dkim")||x.includes("/diagnostics")||x.includes("/verify"))).toEqual([]);

  await advanced(page).click();
  await expect(advanced(page)).toHaveAttribute("aria-expanded","true");
  await expect(card(page)).toContainText("Manual DNS verification");
  await expect(card(page)).toContainText(txtName);
  await expect(card(page).getByRole("button",{name:"Verify DNS",exact:true})).toBeVisible();
  await expect(card(page).getByRole("button",{name:"Check SPF and DMARC publication",exact:true})).toBeVisible();
  await expect(card(page).getByRole("button",{name:"Disable",exact:true})).toBeVisible();
  // The keys load by themselves when the area is opened; no DNS budget is spent.
  await expect(card(page).getByRole("button",{name:"Generate pending DKIM key",exact:true})).toBeVisible();
  await expect(card(page).getByRole("button",{name:"Refresh DKIM keys",exact:true})).toBeVisible();
  expect(api.state.calls.filter(x=>x.endsWith("/dkim"))).toHaveLength(1);
  expect(api.state.calls.filter(x=>x.includes("/diagnostics"))).toEqual([]);

  await advanced(page).click();
  await expect(card(page)).not.toContainText("Manual DNS verification");
});

test("a disabled domain can be enabled from its card",async({page})=>{
  await open(page,{enabled:false});
  await expect(card(page)).toContainText("Disabled");
  await expect(card(page).getByRole("button",{name:"Enable",exact:true})).toBeVisible();
});

test("on a narrow screen the full name and TTL of a record are behind more details",async({page})=>{
  await page.setViewportSize({width:360,height:740});
  const api=mockApi({checks:{dkim:published("x")}});
  await api.attach(page);
  await openSetup(page);
  const record=page.getByTestId("dns-record-ownership");
  await expect(record.getByRole("button",{name:"Copy Value",exact:true})).toBeVisible();
  await expect(record.getByRole("button",{name:"Copy Full name",exact:true})).toHaveCount(0);
  await expect(record.getByRole("button",{name:"Copy TTL (seconds)",exact:true})).toHaveCount(0);
  const more=record.getByRole("button",{name:/^More details/});
  await expect(more).toHaveAttribute("aria-expanded","false");
  await more.click();
  await expect(record.getByRole("button",{name:"Copy Full name",exact:true})).toBeVisible();
  await expect(record.getByRole("button",{name:"Copy TTL (seconds)",exact:true})).toBeVisible();
  await expect(record).toContainText(txtValue);
});

test("on a wide screen the record details are all visible",async({page})=>{
  const api=mockApi();
  await api.attach(page);
  await openSetup(page);
  const record=page.getByTestId("dns-record-ownership");
  await expect(record.getByRole("button",{name:"Copy Full name",exact:true})).toBeVisible();
  await expect(record.getByRole("button",{name:/^More details/})).toHaveCount(0);
});

// Text typed into a field that locks a moment later is silently lost.
test("a field is never open for typing before its section's first load locks it",async({page})=>{
  const api=mockApi({});
  await api.attach(page);
  await page.addInitScript(()=>{
    const seen:boolean[]=[];(window as never as {locked:boolean[]}).locked=seen;
    new MutationObserver(()=>{
      const input=document.querySelector<HTMLInputElement>('input[aria-label="Domain name"]');
      if(input&&seen.at(-1)!==input.readOnly)seen.push(input.readOnly);
    }).observe(document,{subtree:true,childList:true,attributes:true});
  });
  await page.goto("/");
  await section(page,"Domains section");
  await expect(card(page)).toBeVisible();
  await expect(page.getByLabel("Domain name",{exact:true})).toBeEditable();
  expect(await page.evaluate(()=>(window as never as {locked:boolean[]}).locked)).toEqual([true,false]);
});
