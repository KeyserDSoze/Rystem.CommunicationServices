import {test,expect,Page,Route} from "@playwright/test";
import {section} from "./dns-mock";

const identity={id:"11111111-1111-4111-8111-111111111111",tenantId:"22222222-2222-4222-8222-222222222222",username:"owner",
  mustChangePassword:false,isPlatformAdministrator:false};
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const policy=(changes:object={})=>({malwareScan:"required",maxAttachmentsPerMessage:20,maxBytesPerAttachment:52428800,
  maxTotalBytesPerMessage:52428800,version:0,ceilings:{maxAttachmentsPerMessage:20,maxBytesPerMessage:52428800},
  attachmentsConfigured:true,scannerConfigured:true,...changes});

interface Server {policy:ReturnType<typeof policy>;reads:number;writes:unknown[];refuse?:{status:number;code:string}}
async function portal(page:Page,initial:object={}):Promise<Server>{
  const server:Server={policy:policy(initial),reads:0,writes:[]};
  await page.route("**/api/admin/**",async(route:Route)=>{
    const request=route.request(),path=new URL(request.url()).pathname.replace("/api/admin/","");
    if(path==="auth/me")return route.fulfill({json:identity});
    if(path==="auth/csrf")return route.fulfill({json:{token:"synthetic-csrf"}});
    if(path!=="email/attachment-policy")return route.fulfill({status:404});
    if(request.method()==="GET"){server.reads++;return route.fulfill({json:server.policy});}
    expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
    const body=request.postDataJSON();
    server.writes.push(body);
    if(server.refuse)return route.fulfill({status:server.refuse.status,json:{code:server.refuse.code}});
    const {expectedVersion,...saved}=body;
    server.policy={...server.policy,...saved,version:expectedVersion+1};
    return route.fulfill({status:204});
  });
  await page.goto("/");
  await section(page,"Attachments section");
  return server;
}
const count=(page:Page)=>page.getByLabel("Most files in one message (0 to 20; 0 turns attachments off)",{exact:true});
const file=(page:Page)=>page.getByLabel("Largest file (MB, at most 50)",{exact:true});
const total=(page:Page)=>page.getByLabel("Largest total of one message (MB, at most 50)",{exact:true});
const save=(page:Page)=>button(page,"Save attachment rules");

test("the organization reads and changes its attachment rules",async({page})=>{
  const server=await portal(page);
  await expect(count(page)).toHaveValue("20");
  await expect(file(page)).toHaveValue("50");
  await expect(total(page)).toHaveValue("50");
  await expect(button(page,"Required (recommended) ✓")).toHaveAttribute("aria-pressed","true");
  await expect(page.getByText("switched off on this server",{exact:false})).toHaveCount(0);
  await count(page).fill("3");
  await file(page).fill("2,5");
  await total(page).fill("10");
  await button(page,"Not required").click();
  await save(page).click();
  await expect(page.getByText("Attachment rules saved.",{exact:true})).toBeVisible();
  expect(server.writes).toEqual([{malwareScan:"off",maxAttachmentsPerMessage:3,maxBytesPerAttachment:2621440,
    maxTotalBytesPerMessage:10485760,expectedVersion:0}]);
  await expect(button(page,"Not required ✓")).toBeVisible();
  await expect(file(page)).toHaveValue("2.5");
  expect(await page.evaluate(()=>[localStorage.length,sessionStorage.length])).toEqual([0,0]);
});

test("a size that is not a whole number of MB stays exact while it is not edited",async({page})=>{
  const server=await portal(page,{maxBytesPerAttachment:1000,maxTotalBytesPerMessage:2000,version:4});
  await count(page).fill("0");
  await save(page).click();
  await expect(page.getByText("Attachment rules saved.",{exact:true})).toBeVisible();
  expect(server.writes).toEqual([{malwareScan:"required",maxAttachmentsPerMessage:0,maxBytesPerAttachment:1000,
    maxTotalBytesPerMessage:2000,expectedVersion:4}]);
});

test("numbers outside the platform limits are not sent",async({page})=>{
  const server=await portal(page);
  const invalid="Check the numbers: 0 to 20 files, sizes above 0 and at most 50 MB, and no file larger than the total.";
  for(const [field,value] of [[count,"21"],[count,""],[count,"2.5"],[file,"51"],[file,"0"],[total,"50.1"],[total,"10"]] as const){
    await button(page,"Refresh attachment rules").click();
    await expect(count(page)).toHaveValue("20");
    await field(page).fill(value);
    await expect(save(page)).toBeDisabled();
    await expect(page.getByText(invalid,{exact:true})).toBeVisible();
  }
  expect(server.writes).toEqual([]);
});

test("a change made elsewhere is reported and reloaded",async({page})=>{
  const server=await portal(page);
  server.refuse={status:409,code:"version_conflict"};
  await count(page).fill("5");
  await save(page).click();
  await expect(page.getByText("The data changed after it was loaded. Reload and try again.",{exact:true})).toBeVisible();
  await expect(page.getByText("Attachment rules saved.",{exact:true})).toHaveCount(0);
  server.policy=policy({maxAttachmentsPerMessage:7,version:2});
  await button(page,"Refresh attachment rules").click();
  await expect(count(page)).toHaveValue("7");
});

test("a server with attachments switched off says so",async({page})=>{
  await portal(page,{attachmentsConfigured:false,scannerConfigured:false});
  await expect(page.getByText("Attachments are switched off on this server, so no file can be attached yet. Ask the platform operator to switch them on.",{exact:true})).toBeVisible();
  await expect(page.getByText("No virus scanner is set up",{exact:false})).toHaveCount(0);
  await page.getByRole("button",{name:"Italiano",exact:true}).click();
  await expect(page.getByRole("heading",{name:"Allegati",exact:true})).toBeVisible();
  await expect(page.getByText("Gli allegati sono disattivati su questo server, quindi per ora non si può allegare nessun file. Chiedi all’operatore della piattaforma di attivarli.",{exact:true})).toBeVisible();
});

test("a missing scanner is said while the virus check is required, also in Italian",async({page})=>{
  await portal(page,{scannerConfigured:false});
  const notice=page.getByText("No virus scanner is set up on this server. While the virus check is required, files are refused. Ask the platform operator to set one up.",{exact:true});
  await expect(notice).toBeVisible();
  await button(page,"Not required").click();
  await expect(notice).toHaveCount(0);
  await page.getByRole("button",{name:"Italiano",exact:true}).click();
  await button(page,"Obbligatorio (consigliato)").click();
  await expect(page.getByText("Su questo server non è configurato nessun antivirus. Finché il controllo antivirus è obbligatorio, i file vengono rifiutati. Chiedi all’operatore della piattaforma di configurarne uno.",{exact:true})).toBeVisible();
  await expect(button(page,"Salva le regole degli allegati")).toBeVisible();
});
