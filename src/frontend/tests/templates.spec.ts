import {expect,test} from "@playwright/test";
import {bodies,button,keyId,open,order,portal,published,senderId,template,templateId,version} from "./templates-mock";

test("an administrator creates a template, writes it and publishes it",async({page})=>{
  const server=await portal(page);
  await expect(page.getByText("No templates yet.",{exact:true})).toBeVisible();
  await expect(button(page,"Create template")).toBeDisabled();
  await page.getByLabel("Template name",{exact:true}).fill("Order");
  await button(page,"Create template").click();
  // The first draft is made at once, so there is something to write in.
  await expect(page.getByTestId("version-1")).toContainText("Draft");
  expect(bodies(server,"create")).toEqual([{name:"Order"}]);
  expect(bodies(server,"draft")).toEqual([{expectedRevision:0}]);

  await expect(button(page,"Publish")).toBeDisabled();
  await page.getByLabel("Subject",{exact:true}).fill("Welcome {{name}}");
  await page.getByLabel("HTML",{exact:true}).fill("<p>Hello {{name}}</p>");
  await button(page,"Save draft").click();
  await expect(page.getByTestId("example-values").getByLabel("name",{exact:true})).toBeVisible();
  expect(bodies(server,"save")).toEqual([{expectedRevision:1,subject:"Welcome {{name}}",htmlBody:"<p>Hello {{name}}</p>",textBody:""}]);

  // Publishing saves what is on screen first, so nothing typed is left out.
  await page.getByLabel("Subject",{exact:true}).fill("Hello {{name}}");
  await button(page,"Publish").click();
  await expect(page.getByTestId("version-1")).toContainText("Published");
  await expect(page.getByTestId("version-1")).toContainText("In use");
  expect(bodies(server,"save")).toHaveLength(2);
  expect(bodies(server,"publish")).toEqual([{expectedRevision:3}]);
  await expect(page.getByLabel("Subject",{exact:true})).not.toBeEditable();
  await expect(page.getByTestId("template-api")).toContainText(templateId);
});

test("an error is explained in plain words and leads to the place to fix",async({page})=>{
  const server=await portal(page,{templates:[template([order()])]});
  await open(page);
  const html=page.getByLabel("HTML",{exact:true});
  await html.fill("<p>Dear {{name}}</p>\n<img src={{logo}}>");
  server.refuse.save={status:400,body:{code:"invalid_template",part:"html",line:2,column:10,reason:"placeholder_unquoted_value"}};
  await button(page,"Save draft").click();
  const problem=page.getByTestId("template-problem");
  await expect(problem).toContainText("Problem in the HTML, line 2, column 10.");
  await expect(problem).toContainText("Put quotation marks around the value");
  await problem.getByRole("button",{name:"Go to line 2",exact:true}).click();
  await expect(html).toBeFocused();
  expect(await html.evaluate((x:HTMLTextAreaElement)=>x.value.slice(x.selectionStart,x.selectionEnd))).toBe("<img src={{logo}}>");
  // What was typed stays.
  await expect(html).toHaveValue("<p>Dear {{name}}</p>\n<img src={{logo}}>");

  server.refuse.save={status:400,body:{code:"invalid_template",part:"subject",line:1,column:4,reason:"a_reason_added_later"}};
  await button(page,"Save draft").click();
  await expect(problem).toContainText("Problem in the subject, line 1, column 4.");
  await expect(problem).toContainText("This part is not valid (a_reason_added_later).");
  server.refuse.save=undefined;
  await button(page,"Save draft").click();
  await expect(problem).toHaveCount(0);
});

test("a change made by someone else is not overwritten",async({page})=>{
  const server=await portal(page,{templates:[template([order()])]});
  await open(page);
  await page.getByLabel("Subject",{exact:true}).fill("Mine {{number}}");
  server.refuse.save={status:409,body:{code:"version_conflict"}};
  await button(page,"Save draft").click();
  await expect(page.getByRole("alert")).toContainText("The data changed after it was loaded.");
  await expect(page.getByLabel("Subject",{exact:true})).toHaveValue("Mine {{number}}");
  server.templates[0].versions[0]=order({subject:"Theirs {{number}}",revision:5});
  server.refuse.save=undefined;
  await button(page,"Reload template").click();
  await expect(page.getByLabel("Subject",{exact:true})).toHaveValue("Theirs {{number}}");
});

test("versions are activated, retired and edited as a new draft",async({page})=>{
  const server=await portal(page,{templates:[template([published(1),published(2,{subject:"Second {{number}}"})],{current:2,revision:7})]});
  await open(page);
  await expect(page.getByTestId("version-2")).toContainText("In use");
  await expect(page.getByTestId("version-2").getByRole("button",{name:"Retire",exact:true})).toHaveCount(0);
  await expect(page.getByLabel("Subject",{exact:true})).toHaveValue("Second {{number}}");

  await page.getByTestId("version-1").getByRole("button",{name:"Show",exact:true}).click();
  await expect(page.getByLabel("Subject",{exact:true})).toHaveValue("Order {{number}}");
  await page.getByTestId("version-1").getByRole("button",{name:"Use this version",exact:true}).click();
  await expect(page.getByTestId("version-1")).toContainText("In use");
  await page.getByTestId("version-2").getByRole("button",{name:"Retire",exact:true}).click();
  await expect(page.getByTestId("version-2")).toContainText("Retired");
  expect(bodies(server,"activate")).toEqual([{expectedRevision:7}]);
  expect(bodies(server,"retire")).toEqual([{expectedRevision:8}]);

  await button(page,"Edit as new draft").click();
  await expect(page.getByTestId("version-3")).toContainText("Draft");
  await expect(page.getByLabel("Subject",{exact:true})).toBeEditable();
  expect(bodies(server,"draft")).toEqual([{expectedRevision:9,fromVersion:1}]);
});

test("who may use a template is chosen, and archiving asks first",async({page})=>{
  const server=await portal(page,{templates:[template([published(1)],{current:1})]});
  await open(page);
  const usage=page.getByTestId("template-usage");
  await usage.getByRole("button",{name:"Only these senders",exact:true}).click();
  await usage.getByRole("button",{name:"news@acme.org",exact:true}).click();
  await usage.getByRole("button",{name:"Only these API keys",exact:true}).click();
  await usage.getByRole("button",{name:"Shop",exact:true}).click();
  await usage.getByRole("button",{name:"Save who may use it",exact:true}).click();
  await expect.poll(()=>bodies(server,"usage")).toEqual([{expectedRevision:1,allSenders:false,senderIds:[senderId],allKeys:false,keyIds:[keyId]}]);

  await button(page,"Archive template").click();
  expect(bodies(server,"archive")).toEqual([]);
  await button(page,"Confirm archive").click();
  await expect(page.getByText("Archived: it can no longer be sent.",{exact:true})).toBeVisible();
  await expect(page.getByTestId("template-test")).toHaveCount(0);
  await expect(page.getByTestId("template-api")).toHaveCount(0);
});

test("the request for applications names the published template and its variables",async({page})=>{
  await page.context().grantPermissions(["clipboard-read","clipboard-write"]);
  await portal(page,{templates:[template([published(1,{sampleVariables:{number:"A-1",name:"O'Brien",items:[{title:"Book"}],gift:true}})],{current:1})]});
  await open(page);
  const api=page.getByTestId("template-api");
  await api.getByRole("button",{name:"Copy Request for your application",exact:true}).click();
  const command=await page.evaluate(()=>navigator.clipboard.readText());
  expect(command).toContain("curl -X POST 'https://api.acme-mail.com/api/email/messages'");
  expect(command).toContain("-H 'Authorization: Bearer YOUR_API_KEY'");
  expect(command).toContain("-H 'Idempotency-Key: ");
  expect(command).toContain(`"templateId":"${templateId}"`);
  expect(command).toContain(`"senderId":"${senderId}","from":"news@acme.org"`);
  expect(command).toContain(`"name":"O'\\''Brien"`);
  expect(command).not.toContain("templateVersion");
});

for(const [platform,expected] of [[false,"Ask your platform operator to switch on email templates."],
  [true,"\"email_templates\": true"]] as const){
  test(`a server with templates switched off says how to switch them on (${platform?"operator":"organization"})`,async({page})=>{
    const server=await portal(page,{off:true},"en",platform);
    const card=page.getByTestId("templates-off");
    await expect(card).toContainText("Templates are switched off on this server.");
    await expect(card).toContainText(expected);
    if(platform)await expect(card).toContainText("RYSTEM_EMAIL_TEMPLATES=true");
    else await expect(card).not.toContainText("RYSTEM_EMAIL_TEMPLATES");
    await expect(page.getByLabel("Template name",{exact:true})).toHaveCount(0);
    await expect(page.getByRole("alert")).toHaveCount(0);
    expect(server.writes).toEqual([]);
  });
}

test("the screen is in Italian too, with plain-language errors",async({page})=>{
  const server=await portal(page,{templates:[template([order()])]},"it");
  await expect(page.getByRole("heading",{name:"Modelli",exact:true}).first()).toBeVisible();
  await button(page,"Apri Order").click();
  server.refuse.save={status:400,body:{code:"invalid_template",part:"html",line:1,column:1,reason:"unclosed_block"}};
  await button(page,"Salva bozza").click();
  await expect(page.getByTestId("template-problem")).toContainText("Problema nell’HTML, riga 1, colonna 1.");
  await expect(page.getByTestId("template-problem")).toContainText("Manca la chiusura");
});

test("nothing is kept in the browser and the fields are never open before they are filled",async({page})=>{
  let release=()=>{};
  const server=await portal(page,{templates:[template([order()])],hold:{version:new Promise<void>(resolve=>{release=resolve;})}});
  await open(page);
  await expect.poll(()=>server.reads).toContain("email/templates/"+templateId+"/versions/1");
  await expect(page.getByLabel("Subject",{exact:true})).toHaveCount(0);
  release();
  await expect(page.getByLabel("Subject",{exact:true})).toHaveValue("Order {{number}}");
  await page.getByLabel("Subject",{exact:true}).fill("private wording {{number}}");
  await button(page,"Save draft").click();
  await expect.poll(()=>bodies(server,"save").length).toBe(1);
  expect(await page.evaluate(()=>JSON.stringify({...localStorage})+JSON.stringify({...sessionStorage}))).not.toContain("private wording");
});

test("an empty template and an answer outside the contract are handled",async({page})=>{
  await portal(page,{templates:[template([version(1,{state:"deleted" as never})])]});
  await open(page);
  await expect(page.getByRole("alert")).toHaveText("Service unavailable. Try again.");
  await expect(page.getByLabel("Subject",{exact:true})).toHaveCount(0);
});
