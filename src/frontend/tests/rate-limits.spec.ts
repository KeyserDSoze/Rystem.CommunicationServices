import {expect,test,type Page} from "@playwright/test";
import {mockApi,openSetup,published,dkimValue,spfValue,dmarcValue,txtValue} from "./dns-mock";

const id="33333333-3333-4333-8333-333333333333",tenantId="22222222-2222-4222-8222-222222222222";
const session={id,tenantId,username:"owner",mustChangePassword:false,isPlatformAdministrator:false};
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
// What the admin edge answers when its budget is exhausted: no JSON body, only when to retry.
const edge429={status:429,contentType:"text/html",headers:{"Retry-After":"2"},body:"<html>429 Too Many Requests</html>"};

for(const [language,message] of [["en","Too many requests in a short time. Wait a few seconds, then try again."],
  ["it","Troppe richieste in poco tempo. Attendi qualche secondo e riprova."]] as const){
  test(`a screen refused for too many requests says to try again shortly (${language})`,async({page})=>{
    let limited=true;
    await page.route("**/api/admin/**",route=>{
      const path=new URL(route.request().url()).pathname;
      if(path.endsWith("/auth/me"))return route.fulfill({json:session});
      return limited?route.fulfill(edge429):route.fulfill({json:[]});
    });
    await page.goto("/");
    if(language==="it")await button(page,"Italiano").click();
    await expect(page.getByRole("alert").filter({hasText:message})).toBeVisible();
    await button(page,language==="en"?"Domains section":"Sezione domini").click();
    await expect(page.getByRole("alert").filter({hasText:message})).toBeVisible();
    limited=false;
    await button(page,language==="en"?"Refresh domains":"Aggiorna domini").click();
    await expect(page.getByRole("alert")).toHaveCount(0);
  });
}

test("returning to the overview while it is still being read does not read it twice",async({page})=>{
  let reads=0,release=()=>{};
  const held=new Promise<void>(resolve=>{release=resolve;});
  await page.route("**/api/admin/**",async route=>{
    const path=new URL(route.request().url()).pathname;
    if(path.endsWith("/auth/me"))return route.fulfill({json:session});
    if(path.endsWith("/email/readiness")){reads++;await held;return route.fulfill({status:404});}
    return route.fulfill({json:[]});
  });
  await page.goto("/");
  await expect.poll(()=>reads).toBe(1);
  for(let i=0;i<3;i++){
    await button(page,"Domains section").click();
    await button(page,"Overview section").click();
  }
  release();
  await expect(page.getByRole("alert")).toBeVisible();
  expect(reads).toBe(1);
});

test("the setup screen asks whether refresh is on only for a domain that is ready",async({page})=>{
  const waiting=mockApi({verified:false,key:null});
  await waiting.attach(page);
  await openSetup(page);
  await expect(page.getByTestId("dns-checked-at")).toBeVisible();
  // The overview read it once before the setup was opened.
  expect(waiting.state.calls.filter(x=>x.endsWith("/email/readiness"))).toHaveLength(1);
});

test("a ready domain is still told when refresh is off",async({page})=>{
  const api=mockApi({key:"active",keyVerified:true,senders:1,
    checks:{ownership:published(txtValue),dkim:published(dkimValue),spf:published(spfValue),dmarc:published(dmarcValue)}});
  await api.attach(page);
  await openSetup(page);
  await expect(page.getByTestId("setup-ready")).toBeVisible();
  await expect.poll(()=>api.state.calls.filter(x=>x.endsWith("/email/readiness")).length).toBe(2);
});
