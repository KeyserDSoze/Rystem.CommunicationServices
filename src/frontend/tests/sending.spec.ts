import {test,expect,Page,Route} from "@playwright/test";
import {section} from "./dns-mock";

const tenantId="22222222-2222-4222-8222-222222222222",id="11111111-1111-4111-8111-111111111111";
const held="33333333-3333-4333-8333-333333333333",calm="44444444-4444-4444-8444-444444444444";
const identity={id,tenantId,username:"owner",mustChangePassword:false,isPlatformAdministrator:false};
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});

const view=(changes:object={})=>({level:"starting",limits:{perHour:100,perDay:500,perMessage:20},used:{lastHour:80,lastDay:120},
  failures:{answered:50,permanent:4,windowHours:24,minimumAnswered:100,minimumFailures:20,percent:10,automaticPause:true},
  paused:null,history:[],...changes});
const automatic={since:"2026-12-27T08:00:00Z",automatic:true,reason:null,answered:200,failures:30};
const settings={startingPerHour:100,startingPerDay:500,standardPerHour:2000,standardPerDay:10000,perMessage:20,autoPause:true,
  windowHours:24,minimumSample:100,minimumHard:20,hardPercent:10,version:3};
const organization=(changes:object)=>({organizationId:calm,organizationName:"Calm Ltd",level:"standard",perHour:2000,perDay:10000,
  ownPerHour:null,ownPerDay:null,used:{lastHour:10,lastDay:40},failures:{answered:40,permanent:1},paused:null,version:2,...changes});
const overview=()=>({settings,organizations:[
  organization({organizationId:held,organizationName:"Held Ltd",level:"starting",perHour:100,perDay:500,
    used:{lastHour:100,lastDay:300},failures:{answered:200,permanent:30},paused:automatic,version:5}),
  organization({})],
  history:[{at:"2026-12-27T08:00:00Z",action:"paused_automatically",organizationId:held,organizationName:"Held Ltd",by:null,
    reason:null,details:{answered:200,failures:30}}]});

interface Server {platform:boolean;sending:object;overview:object;calls:string[];writes:{path:string;body:unknown}[];
  answer:(path:string)=>{status:number;json?:unknown}}
async function portal(page:Page,changes:Partial<Server>={}):Promise<Server>{
  const server:Server={platform:false,sending:view(),overview:overview(),calls:[],writes:[],answer:()=>({status:204}),...changes};
  await page.route("**/api/admin/**",async(route:Route)=>{
    const request=route.request(),path=new URL(request.url()).pathname.replace("/api/admin/","");
    if(path==="auth/me")return route.fulfill({json:{...identity,isPlatformAdministrator:server.platform}});
    if(path==="auth/csrf")return route.fulfill({json:{token:"synthetic-csrf"}});
    if(request.method()==="POST"){
      expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
      server.writes.push({path,body:request.postDataJSON()});
      const answer=server.answer(path);
      return route.fulfill(answer.json===undefined?{status:answer.status}:{status:answer.status,json:answer.json});
    }
    server.calls.push(path);
    if(path==="email/sending")return route.fulfill({json:server.sending});
    if(path==="platform/sending")return route.fulfill({json:server.overview});
    return route.fulfill({status:404});
  });
  await page.goto("/");
  return server;
}

test("the organization sees what it may send and how close it is",async({page})=>{
  const server=await portal(page);
  await section(page,"Sending limits section");
  await expect(page.getByText("Last hour: 80 of 100 recipients (80%)",{exact:true})).toBeVisible();
  await expect(page.getByText("Last 24 hours: 120 of 500 recipients (24%)",{exact:true})).toBeVisible();
  await expect(page.getByText("One message: at most 20 recipients",{exact:true})).toBeVisible();
  await expect(page.getByText("New organizations start with lower limits.",{exact:false})).toBeVisible();
  await expect(page.getByText("Permanently refused addresses in the last 24 hours: 4 of 50 answered recipients",{exact:true})).toBeVisible();
  await expect(page.getByText("Sending pauses automatically when at least 100 recipients were answered, at least 20 of them were permanently refused and they are 10% or more.",{exact:true})).toBeVisible();
  await expect(page.getByText("Sending is paused",{exact:false})).toHaveCount(0);
  const before=server.calls.filter(x=>x==="email/sending").length;
  await button(page,"Refresh sending limits").click();
  await expect.poll(()=>server.calls.filter(x=>x==="email/sending").length).toBe(before+1);
});

test("a paused organization is told on every page why and what to do",async({page})=>{
  await portal(page,{sending:view({paused:automatic,history:[{at:automatic.since,action:"paused_automatically",reason:null,
    answered:200,failures:30}]})});
  await expect(page.getByText("Sending is paused for your organization. Receiving and reading mail are not affected.",{exact:true})).toBeVisible();
  await button(page,"See why sending is paused").click();
  await expect(page.getByText("30 of 200 answered recipients were permanently refused as unknown or disabled addresses.",{exact:true})).toBeVisible();
  await expect(page.getByText("Remove the addresses that do not exist from your lists, then ask the operator of this service to release the pause. Only the operator can.",{exact:true})).toBeVisible();
  await page.getByRole("button",{name:"Italiano",exact:true}).click();
  await expect(page.getByText("L’invio della tua organizzazione è sospeso. La ricezione e la lettura della posta non sono toccate.",{exact:true})).toBeVisible();
  await expect(page.getByText("30 destinatari su 200 con risposta sono stati rifiutati in modo permanente come indirizzi inesistenti o disattivati.",{exact:true})).toBeVisible();
});

test("a pause by the operator shows the reason given",async({page})=>{
  await portal(page,{sending:view({paused:{...automatic,automatic:false,reason:"Complaints received",answered:null,failures:null}})});
  await section(page,"Sending limits section");
  await expect(page.getByText("The operator paused sending: Complaints received",{exact:true})).toBeVisible();
});

test("the operator sees every organization, the paused first, and changes limits, pauses and releases",async({page})=>{
  const server=await portal(page,{platform:true});
  await section(page,"Platform sending section");
  const first=page.getByTestId("sending-org-"+held),second=page.getByTestId("sending-org-"+calm);
  await expect(first).toContainText("Held Ltd");
  await expect(first).toContainText("Last hour: 100 of 100 recipients (100%)");
  await expect(first).toContainText("Permanently refused: 30 of 200 (15%)");
  await expect(first).toContainText("Paused automatically");
  expect(await page.locator("[data-testid^='sending-org-']").evaluateAll(x=>x.map(y=>y.getAttribute("data-testid")))).toEqual(["sending-org-"+held,"sending-org-"+calm]);

  await first.getByLabel("Why release it",{exact:true}).fill("List cleaned");
  await first.getByRole("button",{name:"Release the pause",exact:true}).click();
  await expect.poll(()=>server.writes.at(-1)).toEqual({path:`platform/sending/organizations/${held}/release`,body:{reason:"List cleaned",version:5}});

  await second.getByRole("button",{name:"Change limits",exact:true}).click();
  await second.getByLabel("Own limit per hour",{exact:true}).fill("300");
  await second.getByRole("button",{name:"Starting level",exact:true}).click();
  await second.getByRole("button",{name:"Save limits",exact:true}).click();
  await expect.poll(()=>server.writes.at(-1)).toEqual({path:`platform/sending/organizations/${calm}/limits`,
    body:{level:"starting",perHour:300,perDay:null,version:2}});

  await second.getByRole("button",{name:"Pause sending",exact:true}).click();
  await expect(second.getByRole("button",{name:"Pause now",exact:true})).toBeDisabled();
  await second.getByLabel("Reason shown to the customer",{exact:true}).fill("Complaints received");
  await second.getByRole("button",{name:"Pause now",exact:true}).click();
  await expect.poll(()=>server.writes.at(-1)).toEqual({path:`platform/sending/organizations/${calm}/pause`,body:{reason:"Complaints received",version:2}});
});

test("the operator changes the platform defaults",async({page})=>{
  const server=await portal(page,{platform:true});
  await section(page,"Platform sending section");
  const defaults=page.getByTestId("sending-defaults");
  await expect(defaults.getByLabel("Standard: recipients per day",{exact:true})).toHaveValue("10000");
  await defaults.getByLabel("Standard: recipients per day",{exact:true}).fill("20000");
  await defaults.getByRole("button",{name:"Pause automatically: on",exact:true}).click();
  await defaults.getByRole("button",{name:"Save defaults",exact:true}).click();
  await expect.poll(()=>server.writes.at(-1)).toEqual({path:"platform/sending/settings",
    body:{...settings,standardPerDay:20000,autoPause:false}});
});

test("a change made meanwhile by someone else is said",async({page})=>{
  await portal(page,{platform:true,answer:()=>({status:409,json:{code:"version_conflict"}})});
  await section(page,"Platform sending section");
  await page.getByTestId("sending-defaults").getByRole("button",{name:"Save defaults",exact:true}).click();
  await expect(page.getByRole("alert")).toHaveText("The data changed after it was loaded. Reload and try again.");
});

test("the operator's screen is only for the platform",async({page})=>{
  await portal(page);
  await expect(button(page,"Sending limits section")).toBeVisible();
  await expect(button(page,"Platform sending section")).toHaveCount(0);
});
