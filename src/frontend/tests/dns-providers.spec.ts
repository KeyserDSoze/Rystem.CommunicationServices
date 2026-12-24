import {test,expect,type Page} from "@playwright/test";

const tenantId="22222222-2222-4222-8222-222222222222",connectionId="66666666-6666-4666-8666-666666666666";
const session={id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false};
const zoneId="023e105f4ecef8ad9ca31a8372d0c353",hostedZone="Z0EXAMPLE1234567";
const token="cfut_SyntheticTokenSyntheticTokenSynthetic0123456789",keyId="AKIAEXAMPLEEXAMPLE00",secretKey="wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY";
const keyFile='{"type":"service_account","private_key":"synthetic-private-key","client_email":"dns@example.iam.gserviceaccount.com"}';

type Connection=Record<string,unknown>;
const connection=(overrides:Connection={}):Connection=>({id:connectionId,provider:"cloudflare",credential:"api_token",
  zoneResourceId:"cloudflare/"+zoneId+"/acme.org",zoneName:"acme.org",recordTypes:["TXT","MX"],directoryId:null,applicationId:null,
  status:"active",lastCheck:"success",checkedAt:"2026-12-24T10:00:00Z",createdAt:"2026-12-24T09:00:00Z",revokedAt:null,...overrides});

interface State {azure:boolean;cloudflare:boolean;route53:boolean;googleCloudDns:boolean;connections:Connection[];
  refusal:{status:number;code:string}|null;posts:{path:string;body:unknown}[]}

async function mock(page:Page,overrides:Partial<State>={}){
  const state:State={azure:true,cloudflare:true,route53:true,googleCloudDns:true,connections:[],refusal:null,posts:[],...overrides};
  await page.route("**/api/admin/**",route=>{
    const request=route.request(),path=new URL(request.url()).pathname,method=request.method();
    if(path.endsWith("/auth/me"))return route.fulfill({json:session});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    if(!path.startsWith("/api/admin/email/dns/connections"))return route.fulfill({json:[]});
    if(method==="GET")return route.fulfill({json:{azureDns:{enabled:state.azure,managedIdentity:false,servicePrincipal:state.azure},
      providers:{cloudflare:state.cloudflare,route53:state.route53,googleCloudDns:state.googleCloudDns},
      simulated:false,consentVersion:"dns-consent-v1",connections:state.connections}});
    state.posts.push({path,body:request.postDataJSON()});
    if(state.refusal)return route.fulfill({status:state.refusal.status,json:{code:state.refusal.code}});
    if(path.endsWith("/check"))state.connections=[{...state.connections[0],status:"check_failed",lastCheck:"unauthorized"}];
    if(path.endsWith("/credential"))state.connections=[{...state.connections[0],status:"active",lastCheck:"success"}];
    if(path.endsWith("/check")||path.endsWith("/credential"))return route.fulfill({json:state.connections[0]});
    const sent=request.postDataJSON() as Connection;
    state.connections=[connection({provider:sent.provider,credential:sent.credential,zoneResourceId:sent.zoneResourceId})];
    return route.fulfill({status:201,json:state.connections[0]});
  });
  await page.goto("/");
  await page.getByRole("button",{name:"DNS connections section",exact:true}).click();
  return state;
}
const provider=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const consent=(page:Page)=>page.getByRole("button",{name:/I allow the platform to create and change/}).click();
const connect=(page:Page)=>page.getByRole("button",{name:"Connect zone",exact:true});
const common={recordTypes:["TXT","MX"],consentVersion:"dns-consent-v1",accepted:true};

test("Cloudflare: the token to create is spelled out, sent once and forgotten",async({page})=>{
  const state=await mock(page);
  await provider(page,"Cloudflare").click();
  const steps=page.getByTestId("dns-instructions");
  for(const text of ["Zone · DNS · Edit","Zone · Zone · Read","Specific zone","Global API Key"])await expect(steps).toContainText(text);
  await page.getByLabel("Domain of the zone",{exact:true}).fill("Acme.org.");
  await page.getByLabel("Zone ID",{exact:true}).fill(zoneId.toUpperCase());
  await expect(connect(page)).toBeDisabled();
  await page.getByLabel("API token",{exact:true}).fill(token);
  await consent(page);
  await connect(page).click();
  await expect(page.getByTestId("dns-connection")).toContainText("Cloudflare");
  expect(state.posts[0].body).toEqual({provider:"cloudflare",credential:"api_token",zoneResourceId:"cloudflare/"+zoneId+"/acme.org",...common,apiToken:token});
  expect(await page.content()).not.toContain(token);
});

test("Route 53: a policy for this hosted zone only is shown ready to copy",async({page})=>{
  const state=await mock(page);
  await provider(page,"Amazon Route 53").click();
  await page.getByLabel("Domain of the zone",{exact:true}).fill("acme.org");
  await page.getByLabel("Hosted zone ID",{exact:true}).fill("/hostedzone/"+hostedZone);
  const policy=page.getByTestId("dns-policy");
  const read=async()=>JSON.parse(await policy.innerText());
  expect(await read()).toEqual({Version:"2012-10-17",Statement:[
    {Effect:"Allow",Action:["route53:GetHostedZone","route53:ListResourceRecordSets"],Resource:"arn:aws:route53:::hostedzone/"+hostedZone},
    {Effect:"Allow",Action:"route53:ChangeResourceRecordSets",Resource:"arn:aws:route53:::hostedzone/"+hostedZone,
      Condition:{"ForAllValues:StringEquals":{"route53:ChangeResourceRecordSetsRecordTypes":["TXT","MX"]}}}]});
  await page.getByRole("button",{name:"MX records",exact:true}).click();
  expect((await read()).Statement[1].Condition["ForAllValues:StringEquals"]["route53:ChangeResourceRecordSetsRecordTypes"]).toEqual(["TXT"]);
  await page.getByRole("button",{name:"MX records",exact:true}).click();
  await page.getByLabel("Access key ID",{exact:true}).fill(keyId);
  await page.getByLabel("Secret access key",{exact:true}).fill(secretKey);
  await consent(page);
  await connect(page).click();
  await expect(page.getByTestId("dns-connection")).toContainText("Amazon Route 53");
  expect(state.posts[0].body).toEqual({provider:"route53",credential:"access_key",zoneResourceId:"route53/"+hostedZone+"/acme.org",...common,
    accessKeyId:keyId,secretAccessKey:secretKey});
  expect(await page.content()).not.toContain(secretKey);
});

test("Google Cloud DNS: the role, the account and the key file are explained",async({page})=>{
  const state=await mock(page);
  await provider(page,"Google Cloud DNS").click();
  const steps=page.getByTestId("dns-instructions");
  for(const text of ["dns.managedZones.get","dns.resourceRecordSets.list","dns.resourceRecordSets.create","dns.resourceRecordSets.update",
    "dns.resourceRecordSets.delete","dns.changes.create","only on this zone"])await expect(steps).toContainText(text);
  await page.getByLabel("Domain of the zone",{exact:true}).fill("acme.org");
  await page.getByLabel("Project ID",{exact:true}).fill("example-project-1");
  await page.getByLabel("Zone name in Google Cloud",{exact:true}).fill("acme-zone");
  await page.getByLabel("Service account key (JSON)",{exact:true}).fill(keyFile);
  await consent(page);
  await connect(page).click();
  await expect(page.getByTestId("dns-connection")).toContainText("Google Cloud DNS");
  expect(state.posts[0].body).toEqual({provider:"google_cloud_dns",credential:"service_account",
    zoneResourceId:"google/example-project-1/acme-zone/acme.org",...common,serviceAccountKey:keyFile});
  expect(await page.content()).not.toContain("synthetic-private-key");
});

test("only the providers the operator switched on are offered",async({page})=>{
  await mock(page,{azure:false,route53:false,googleCloudDns:false});
  await expect(page.getByLabel("API token",{exact:true})).toBeVisible();
  for(const name of ["Azure DNS","Amazon Route 53","Google Cloud DNS"])await expect(provider(page,name)).toHaveCount(0);
  await expect(page.getByText("Connecting a DNS provider is switched off",{exact:false})).toHaveCount(0);
});

test("the Cloudflare Global API Key is refused with the reason",async({page})=>{
  await mock(page,{refusal:{status:400,code:"dns_account_credential"}});
  await provider(page,"Cloudflare").click();
  await page.getByLabel("Domain of the zone",{exact:true}).fill("acme.org");
  await page.getByLabel("Zone ID",{exact:true}).fill(zoneId);
  await page.getByLabel("API token",{exact:true}).fill("0123456789abcdef0123456789abcdef01234");
  await consent(page);
  await connect(page).click();
  await expect(page.getByRole("alert")).toContainText("opens your whole account");
});

test("a failed check says what to verify at that provider, and the credential can be replaced",async({page})=>{
  const state=await mock(page,{connections:[connection({provider:"route53",credential:"access_key",zoneResourceId:"route53/"+hostedZone+"/acme.org"})]});
  const card=page.getByTestId("dns-connection");
  await card.getByRole("button",{name:"Check access: acme.org",exact:true}).click();
  await expect(card).toContainText("The access key was refused");
  await card.getByRole("button",{name:"Replace credential: acme.org",exact:true}).click();
  const save=page.getByRole("button",{name:"Save credential",exact:true});
  await page.getByLabel("New access key ID",{exact:true}).fill(keyId);
  await expect(save).toBeDisabled();
  await page.getByLabel("New secret access key",{exact:true}).fill(secretKey);
  await save.click();
  await expect(card).toContainText("Working");
  expect(state.posts.at(-1)?.body).toEqual({accessKeyId:keyId,secretAccessKey:secretKey});
  expect(await page.content()).not.toContain(secretKey);
  await card.getByRole("button",{name:"Revoke: acme.org",exact:true}).click();
  await expect(card).toContainText("delete the access key");
});

test("the instructions are in Italian too, and fit a narrow screen",async({page})=>{
  await mock(page);
  await page.getByRole("button",{name:"Italiano"}).click();
  await page.setViewportSize({width:360,height:800});
  for(const name of ["Cloudflare","Amazon Route 53","Google Cloud DNS"]){
    await provider(page,name).click();
    await expect(page.getByTestId("dns-instructions")).toContainText(name==="Cloudflare"?"solo il tuo dominio":"solo");
    expect(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1)).toBe(true);
  }
});
