import {test,expect,type Page} from "@playwright/test";
import {dmarcValue,domainId,include,mockApi,name,openSetup,published,spfValue,txtName,txtValue,type State} from "./dns-mock";

const connectionId="66666666-6666-4666-8666-666666666666",planId="77777777-7777-4777-8777-777777777777",operationId="88888888-8888-4888-8888-888888888888";
const spfChange="aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",dmarcChange="bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
const oldSpf="v=spf1 include:other.test -all",newSpf="v=spf1 include:other.test include:"+include+" -all";
const connection={id:connectionId,provider:"azure_dns",credential:"managed_identity",
  zoneResourceId:"/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg/providers/Microsoft.Network/dnsZones/acme.org",
  zoneName:"acme.org",recordTypes:["TXT","MX"],directoryId:null,applicationId:null,status:"active",lastCheck:"success",
  checkedAt:"2026-12-24T10:00:00Z",createdAt:"2026-12-24T09:00:00Z",revokedAt:null};
const change=(id:string,purpose:string,recordName:string,kind:string,extra:object={})=>({id,purpose,name:recordName,type:"TXT",kind,ttl:3600,
  add:[] as string[],remove:[] as string[],current:[] as string[],requiresApproval:false,reason:null,...extra});

interface Options {connections?:object[];enabled?:boolean;simulated?:boolean;blocked?:string|null;refusal?:{status:number;code:string};
  pending?:number;state?:string;language?:"en"|"it";history?:object[];undo?:object[];more?:object[]}

async function setup(page:Page,options:Options={},state:Partial<State>={}){
  const api=mockApi(state);
  await api.attach(page);
  const posts:{path:string;body:unknown}[]=[];
  let waiting=options.pending??1;
  const changes=[change(dmarcChange,"dmarc","_dmarc."+name,"create",{add:[dmarcValue]}),
    change(spfChange,"spf",name,"replace",{add:[newSpf],remove:[oldSpf],current:[oldSpf],requiresApproval:true,reason:"spf_include_missing"}),
    change("cccccccc-cccc-4ccc-8ccc-cccccccccccc","ownership",txtName,"satisfied",{current:[txtValue]}),...options.more??[]];
  const operation=(current:string)=>({id:operationId,planId,connectionId,state:current,createdAt:"2026-12-24T10:00:00Z",completedAt:null,rollbackOf:null,
    results:current==="pending"?[]:[{changeId:dmarcChange,name:"_dmarc."+name,type:"TXT",state:"applied",added:[dmarcValue],removed:[]},
      {changeId:spfChange,name,type:"TXT",state:current==="applied"?"applied":"conflict",added:[newSpf],removed:[oldSpf]}]});
  const dns="/api/admin/email/domains/"+domainId+"/dns";
  await page.route(/\/api\/admin\/email\/(dns\/connections|domains\/[^/]+\/dns\/(plans|operations))/,route=>{
    const request=route.request(),path=new URL(request.url()).pathname;
    if(path==="/api/admin/email/dns/connections")return route.fulfill({json:{azureDns:{enabled:options.enabled??true,managedIdentity:true,servicePrincipal:true},
      providers:{cloudflare:options.enabled??true,route53:false,googleCloudDns:false},simulated:options.simulated??false,consentVersion:"dns-consent-v2",connections:options.connections??[connection]}});
    if(path===dns+"/operations"&&request.method()==="GET")return route.fulfill({json:options.history??[]});
    if(path===dns+"/operations/"+operationId)return route.fulfill({json:operation(waiting-->0?"applying":options.state??"applied")});
    posts.push({path,body:request.postDataJSON()});
    if(path.endsWith("/rollback"))return route.fulfill({status:201,json:{id:planId,connectionId,rollbackOf:earlierId,
      expiresAt:"2099-01-01T00:00:00Z",blocked:null,changes:options.undo??undo}});
    if(options.refusal)return route.fulfill({status:options.refusal.status,json:{code:options.refusal.code}});
    if(path===dns+"/plans")return route.fulfill({status:201,json:{id:planId,connectionId,expiresAt:"2099-01-01T00:00:00Z",blocked:options.blocked??null,changes}});
    return route.fulfill({status:202,json:operation("pending")});
  });
  await openSetup(page,options.language);
  return {api,posts};
}
const panel=(page:Page)=>page.getByTestId("dns-apply");

const earlierId="99999999-9999-4999-8999-999999999999";
const earlier=(extra:object={})=>({id:earlierId,planId,connectionId,state:"applied",rollbackOf:null,
  createdAt:"2026-12-23T10:00:00Z",completedAt:"2026-12-23T10:00:05Z",
  results:[{changeId:spfChange,name,type:"TXT",state:"applied",added:[newSpf],removed:[oldSpf]}],...extra});
const undo=[change(spfChange,"spf",name,"replace",{add:[oldSpf],remove:[newSpf],current:[newSpf],requiresApproval:true}),
  change(dmarcChange,"dmarc","_dmarc."+name,"blocked",{current:["v=DMARC1; p=reject"],reason:"changed_outside"})];

test("one preview and one confirmation publish the changes, existing values only when approved",async({page})=>{
  const {api,posts}=await setup(page);
  await panel(page).getByRole("button",{name:"Preview changes in Azure DNS",exact:true}).click();
  await expect(panel(page)).toContainText(dmarcValue);
  await expect(panel(page)).toContainText(oldSpf);
  await expect(panel(page)).toContainText("Already correct");
  expect(posts).toHaveLength(1);
  expect(posts[0].body).toEqual({connectionId});
  const approve=panel(page).getByRole("button",{name:/Replace the existing value of /});
  await expect(approve).toHaveAttribute("aria-pressed","false");
  api.state.checks={spf:published(spfValue)};
  const checks=api.state.calls.filter(x=>x.endsWith("/dns/verify")).length;
  await approve.click();
  await panel(page).getByRole("button",{name:"Confirm and apply",exact:true}).click();
  await expect(panel(page)).toContainText("Changes applied",{timeout:10000});
  await expect(panel(page)).toContainText("Previous value");
  expect(posts[1]).toEqual({path:"/api/admin/email/domains/"+domainId+"/dns/plans/"+planId+"/apply",body:{approvedChangeIds:[spfChange]}});
  // The records are checked again by themselves.
  await expect.poll(()=>api.state.calls.filter(x=>x.endsWith("/dns/verify")).length).toBeGreaterThan(checks);
});

test("a service record of mail programs is previewed like the others",async({page})=>{
  const value="0 1 993 imap.platform.test";
  await setup(page,{more:[change("dddddddd-dddd-4ddd-8ddd-dddddddddddd","client_discovery","_imaps._tcp."+name,"create",{type:"SRV",add:[value]})]},
    {services:true});
  await panel(page).getByRole("button",{name:"Preview changes in Azure DNS",exact:true}).click();
  await expect(panel(page)).toContainText("Mail program setup · SRV · _imaps._tcp."+name);
  await expect(panel(page)).toContainText(value);
});

test("without approval only safe changes are sent, and a conflict is reported",async({page})=>{
  const {posts}=await setup(page,{state:"partially_applied",pending:0});
  await panel(page).getByRole("button",{name:"Preview changes in Azure DNS",exact:true}).click();
  await panel(page).getByRole("button",{name:"Confirm and apply",exact:true}).click();
  await expect(panel(page)).toContainText("Only some changes were applied",{timeout:10000});
  await expect(panel(page)).toContainText("Changed in the meantime");
  expect(posts[1].body).toEqual({approvedChangeIds:[]});
});

test("a blocked plan is shown and cannot be applied",async({page})=>{
  await setup(page,{blocked:"name_servers_mismatch"});
  await panel(page).getByRole("button",{name:"Preview changes in Azure DNS",exact:true}).click();
  await expect(panel(page)).toContainText("uses other name servers");
  await expect(panel(page).getByRole("button",{name:"Confirm and apply",exact:true})).toBeDisabled();
});

test("without a connection for the zone the portal points to DNS connections",async({page})=>{
  await setup(page,{connections:[{...connection,zoneName:"other.org"}]});
  await expect(panel(page).getByRole("button",{name:/Preview changes/})).toHaveCount(0);
  await panel(page).getByRole("button",{name:"Open DNS connections",exact:true}).click();
  await expect(page.getByRole("button",{name:"Refresh DNS connections",exact:true})).toBeVisible();
});

test("an installation without the integration shows nothing about it",async({page})=>{
  await setup(page,{enabled:false,connections:[]});
  await expect(page.getByTestId("dns-summary")).toBeVisible();
  await expect(panel(page)).toHaveCount(0);
});

test("a simulated provider is labelled and an expired preview is explained",async({page})=>{
  await setup(page,{simulated:true,refusal:{status:409,code:"dns_plan_expired"}});
  await expect(panel(page)).toContainText("Simulated provider");
  await panel(page).getByRole("button",{name:"Preview changes in Azure DNS",exact:true}).click();
  await expect(page.getByRole("alert")).toContainText("The preview expired");
});

test("the preview is in Italian too",async({page})=>{
  await setup(page,{language:"it"});
  await panel(page).getByRole("button",{name:"Anteprima delle modifiche in Azure DNS",exact:true}).click();
  await expect(panel(page).getByRole("button",{name:"Conferma e applica",exact:true})).toBeVisible();
});

test("changes made by the portal can be undone after a preview",async({page})=>{
  const {posts}=await setup(page,{history:[earlier()],pending:0});
  await expect(panel(page)).toContainText("Changes made by the portal");
  await panel(page).getByRole("button",{name:/^Undo these changes/}).click();
  await expect(panel(page)).toContainText("This is what undoing would do");
  await expect(panel(page)).toContainText("can fail checks");
  await expect(panel(page)).toContainText("Will put back the previous value");
  await expect(panel(page)).toContainText("Changed outside the portal since then: left as it is");
  await expect(panel(page)).toContainText(oldSpf);
  expect(posts).toEqual([{path:"/api/admin/email/domains/"+domainId+"/dns/operations/"+earlierId+"/rollback",body:{}}]);
  await panel(page).getByRole("button",{name:/Replace the existing value of /}).click();
  await panel(page).getByRole("button",{name:"Confirm and undo",exact:true}).click();
  // The history reappears at once, already reading "Changes applied" for the earlier operation.
  await expect.poll(()=>posts.length).toBe(2);
  await expect(panel(page)).toContainText("Changes applied",{timeout:10000});
  expect(posts[1].body).toEqual({approvedChangeIds:[spfChange]});
});

test("an undo, or a change that did nothing, offers no undo",async({page})=>{
  await setup(page,{history:[earlier({rollbackOf:operationId}),earlier({id:operationId,state:"failed",results:[]})]});
  await expect(panel(page)).toContainText("Undo of earlier changes");
  await expect(panel(page).getByRole("button",{name:/^Undo these changes/})).toHaveCount(0);
});

test("undoing is explained in Italian",async({page})=>{
  await setup(page,{language:"it",history:[earlier()]});
  await panel(page).getByRole("button",{name:/^Annulla queste modifiche/}).click();
  await expect(panel(page)).toContainText("Cambiato fuori dal portale");
  await expect(panel(page).getByRole("button",{name:"Conferma e annulla le modifiche",exact:true})).toBeVisible();
});

test("the preview names the provider of the connection",async({page})=>{
  await setup(page,{connections:[{...connection,provider:"cloudflare",credential:"api_token",zoneResourceId:"cloudflare/023e105f4ecef8ad9ca31a8372d0c353/acme.org"}]});
  await panel(page).getByRole("button",{name:"Preview changes in Cloudflare",exact:true}).click();
  await expect(panel(page)).toContainText("Nothing has been changed yet");
});
