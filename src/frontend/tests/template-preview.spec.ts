import {expect,test,Page} from "@playwright/test";
import {bodies,button,open,order,otherSenderId,portal,published,senderId,template} from "./templates-mock";

const values=(page:Page)=>page.getByTestId("example-values");
async function draft(page:Page,changes={}){
  const server=await portal(page,{templates:[template([order()])],...changes});
  await open(page);
  return server;
}

test("the example values follow the variables of the template",async({page})=>{
  const server=await draft(page);
  await values(page).getByLabel("number",{exact:true}).fill("17");
  await values(page).getByLabel("name",{exact:true}).fill("Ada");
  await values(page).getByLabel("items 1: title",{exact:true}).fill("Book");
  await button(page,"Add to items").click();
  await values(page).getByLabel("items 2: title",{exact:true}).fill("Pen");
  await button(page,"gift").click();
  await button(page,"Save and preview").click();
  await expect(page.getByTestId("template-preview")).toContainText("Order 17");
  const expected={number:"17",name:"Ada",items:[{title:"Book"},{title:"Pen"}],gift:true};
  expect(bodies(server,"save")[0].sampleVariables).toEqual(expected);
  expect(bodies(server,"preview")).toEqual([{version:1,variables:expected}]);
  await button(page,"Remove items 2").click();
  await button(page,"Save and preview").click();
  await expect.poll(()=>bodies(server,"preview").length).toBe(2);
  expect(bodies(server,"preview")[1].variables.items).toEqual([{title:"Book"}]);
});

test("the preview shows subject, text and warnings and runs nothing from the message",async({page})=>{
  const outside:string[]=[];
  page.on("request",request=>{if(new URL(request.url()).host!=="127.0.0.1:4173")outside.push(request.url());});
  await draft(page,{preview:{subject:"Order 17",textBody:"Dear Ada (text)",textGenerated:true,warnings:["generated_text","http_link","script"],
    htmlBody:`<link rel="preconnect" href="https://tracker.acme-mail.com"><meta http-equiv="refresh" content="0;url=https://away.acme-mail.com">
      <base href="https://base.acme-mail.com/"><script>parent.injected=true;document.title="ran"</script>
      <h1 style="color:rgb(1, 2, 3)">Hello Ada</h1><img src="https://cdn.acme-mail.com/logo.png" alt="logo">
      <table background="https://cdn.acme-mail.com/bg.png"><tr><td>cell</td></tr></table>
      <a href="https://shop.acme-mail.com/x">Open the shop</a><img src="x" onerror="parent.injected=true">`}});
  await button(page,"Save and preview").click();
  const preview=page.getByTestId("template-preview");
  await expect(preview).toContainText("Order 17");
  await expect(preview).toContainText("Dear Ada (text)");
  await expect(preview).toContainText("The plain text version was written automatically from the HTML.");
  await expect(preview).toContainText("Some links or images use http.");
  await expect(preview).toContainText("Mail programs remove scripts.");
  const frame=preview.locator("iframe");
  await expect(frame).toHaveAttribute("sandbox","");
  await expect(frame).toHaveAttribute("title","HTML preview");
  const source=await frame.getAttribute("srcdoc");
  expect(source).toMatch(/^<!doctype html><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:">/);
  const inside=page.frameLocator("[data-testid=template-preview] iframe");
  await expect(inside.getByRole("heading",{name:"Hello Ada"})).toHaveCSS("color","rgb(1, 2, 3)");
  await expect(inside.locator("img").first()).toHaveAttribute("src",/^data:image\//);
  await inside.getByText("Open the shop").click();
  await expect(inside.getByRole("heading",{name:"Hello Ada"})).toBeVisible();
  expect(await page.evaluate(()=>(window as unknown as {injected?:boolean}).injected)).toBeUndefined();
  expect(outside).toEqual([]);
});

test("a value that does not fit is named next to the preview",async({page})=>{
  const server=await draft(page);
  const problem=page.getByTestId("template-problem");
  for(const [body,text] of [
    [{code:"missing_template_variable",variable:"name"},"Fill in an example value for “name”."],
    [{code:"invalid_template_variable",variable:"link"},"The value of “link” cannot be used there."],
    [{code:"template_rendered_too_large"},"The message is too large."],
    [{code:"template_rendered_empty"},"One part of the message is empty with these values."],
    [{code:"invalid_rendered_subject"},"The subject is empty, too long or contains a line break."],
    [{code:"invalid_template_variables"},"The example values are too large or too deeply nested."]] as const){
    server.refuse.preview={status:400,body};
    await button(page,"Save and preview").click();
    await expect(problem).toContainText(text);
    await expect(page.getByTestId("template-preview")).toHaveCount(0);
  }
});

test("a test goes from a chosen sender to one address and is followed",async({page})=>{
  const server=await draft(page);
  const test_=page.getByTestId("template-test");
  await expect(test_.getByRole("button",{name:"Send test email",exact:true})).toBeDisabled();
  await test_.getByRole("button",{name:"news@acme.org",exact:true}).click();
  await test_.getByLabel("Send to",{exact:true}).fill("owner@example.org");
  await values(page).getByLabel("name",{exact:true}).fill("Ada");
  await test_.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(page.getByTestId("template-test-status")).toContainText("Accepted by the mail relay");
  // The draft on screen is saved first: that is what is sent.
  expect(server.writes.map(x=>x.action)).toEqual(["save","test"]);
  const sent=bodies(server,"test")[0];
  expect(sent).toEqual({version:1,senderId,recipient:"owner@example.org",variables:bodies(server,"save")[0].sampleVariables,
    requestId:expect.stringMatching(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/)});
  // A second test is a new request; nothing unchanged is saved again.
  await test_.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect.poll(()=>bodies(server,"test").length).toBe(2);
  expect(bodies(server,"test")[1].requestId).not.toBe(sent.requestId);
  expect(bodies(server,"save")).toHaveLength(1);
});

test("a test whose answer was lost is retried as the same request",async({page})=>{
  const server=await draft(page);
  const test_=page.getByTestId("template-test");
  await test_.getByRole("button",{name:"news@acme.org",exact:true}).click();
  await test_.getByLabel("Send to",{exact:true}).fill("owner@example.org");
  server.refuse.test={status:500,body:{}};
  await test_.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(page.getByRole("alert")).toBeVisible();
  server.refuse.test=undefined;
  await test_.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(page.getByTestId("template-test-status")).toBeVisible();
  const [first,second]=bodies(server,"test");
  expect(second.requestId).toBe(first.requestId);
});

test("a refused test says why in plain words",async({page})=>{
  const server=await portal(page,{templates:[template([published(1)],{current:1,usage:{allSenders:false,senderIds:[otherSenderId],allKeys:true,keyIds:[]}})]});
  await open(page);
  const test_=page.getByTestId("template-test");
  // Only the senders that may use the template are offered.
  await expect(test_.getByRole("button",{name:"billing@acme.org",exact:true})).toBeVisible();
  await expect(test_.getByRole("button",{name:"news@acme.org",exact:true})).toHaveCount(0);
  await test_.getByLabel("Send to",{exact:true}).fill("owner@example.org");
  for(const [status,code,text] of [
    [409,"template_sender_not_allowed","This sender may not use this template."],
    [409,"template_unavailable","This version can no longer be sent."],
    [409,"recipient_suppressed","This address is on the suppression list"],
    [409,"sender_not_ready","This sender cannot send yet"],
    [400,"recipient_invalid","Enter one complete email address."],
    [422,"content_rejected","This message was not sent: it looks like spam or abuse. Change its content and try again."],
    [503,"content_check_unavailable","This message was not sent: it could not be checked for spam and abuse. Try again in a few minutes."]] as const){
    server.refuse.test={status,body:{code}};
    await test_.getByRole("button",{name:"Send test email",exact:true}).click();
    await expect(page.getByRole("alert")).toContainText(text);
  }
  server.refuse.test={status:429,body:{code:"test_limit_reached"},retry:"1750"};
  await test_.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(page.getByRole("alert")).toContainText("Try again in 30 minutes.");
  await expect(page.getByTestId("template-test-status")).toHaveCount(0);
  expect(bodies(server,"save")).toEqual([]);
  expect(bodies(server,"test").every(x=>x.senderId===otherSenderId&&x.version===1)).toBe(true);
});
