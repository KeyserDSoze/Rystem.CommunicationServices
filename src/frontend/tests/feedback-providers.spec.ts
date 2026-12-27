import {test,expect,Page} from "@playwright/test";
import {section} from "./dns-mock";

const identity={id:"11111111-1111-4111-8111-111111111111",tenantId:"22222222-2222-4222-8222-222222222222",username:"platform",
  mustChangePassword:false,isPlatformAdministrator:true};
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});

async function portal(page:Page,bounceHost:string|null,providers:string[],status=200,addresses:string[]=[]){
  const writes:unknown[]=[];
  let version=0;
  await page.route("**/api/admin/**",async route=>{
    const request=route.request(),path=new URL(request.url()).pathname;
    if(path.endsWith("/auth/me"))return route.fulfill({json:identity});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    if(path.endsWith("/delivery/feedback-providers")){
      if(request.method()==="POST"){
        expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
        writes.push(request.postDataJSON());
        if(status!==200)return route.fulfill({status,json:{code:status===409?"version_conflict":"invalid_request"}});
        ({providers,addresses}=request.postDataJSON());version++;
      }
      return route.fulfill({json:{providers,addresses,bounceHost,version}});
    }
    return route.fulfill({status:404});
  });
  await page.goto("/");
  await section(page,"Platform delivery section");
  return writes;
}

test("the operator sees where reports arrive and lists the providers it believes",async({page})=>{
  const writes=await portal(page,"mx.example.test",[]);
  const panel=page.getByTestId("feedback-providers");
  await expect(panel.getByText("fbl@mx.example.test",{exact:true})).toBeVisible();
  await expect(panel.getByText("Nothing is listed: every report is ignored.",{exact:true})).toBeVisible();
  await panel.getByLabel("Providers whose reports count",{exact:true}).fill(" arf.mail.yahoo.com,  hotmail.com staff@hotmail.com, ");
  await button(page,"Save providers").click();
  await expect(panel.getByText("Providers saved.",{exact:true})).toBeVisible();
  expect(writes).toEqual([{providers:["arf.mail.yahoo.com","hotmail.com staff@hotmail.com"],addresses:[],expectedVersion:0}]);
  await expect(panel.getByLabel("Providers whose reports count",{exact:true})).toHaveValue("arf.mail.yahoo.com, hotmail.com staff@hotmail.com");
  await expect(panel.getByText("Nothing is listed",{exact:false})).toHaveCount(0);
  await button(page,"Italiano").click();
  await expect(panel.getByText("Segnalazioni di spam dei provider",{exact:true})).toBeVisible();
  await expect(panel.getByLabel("Provider le cui segnalazioni valgono",{exact:true})).toBeVisible();
});

test("the operator lists the other addresses reports may be written to",async({page})=>{
  const writes=await portal(page,"mx.example.test",["arf.mail.yahoo.com"],200,["loops@operator.test"]);
  const panel=page.getByTestId("feedback-providers"),field=panel.getByLabel("Other addresses reports may be written to",{exact:true});
  await expect(field).toHaveValue("loops@operator.test");
  await expect(panel.getByText("A report counts only when it is written to the address above or to one listed here.",{exact:false})).toBeVisible();
  await field.fill("loops@operator.test, reports@operator.test,");
  await button(page,"Save providers").click();
  await expect(panel.getByText("Providers saved.",{exact:true})).toBeVisible();
  expect(writes).toEqual([{providers:["arf.mail.yahoo.com"],addresses:["loops@operator.test","reports@operator.test"],expectedVersion:0}]);
  await expect(field).toHaveValue("loops@operator.test, reports@operator.test");
  await button(page,"Italiano").click();
  await expect(panel.getByLabel("Altri indirizzi a cui possono essere intestate le segnalazioni",{exact:true})).toBeVisible();
  await expect(panel.getByText("Una segnalazione vale solo se è intestata",{exact:false})).toBeVisible();
});

test("without a bounce host there is no address to give, and a refused list is said",async({page})=>{
  await portal(page,null,["arf.mail.yahoo.com"],400);
  const panel=page.getByTestId("feedback-providers");
  await expect(panel.getByText("Set the bounce host in direct delivery first: reports are sent to it.",{exact:true})).toBeVisible();
  await panel.getByLabel("Providers whose reports count",{exact:true}).fill("nonsense");
  await button(page,"Save providers").click();
  await expect(page.getByRole("alert")).toBeVisible();
});
