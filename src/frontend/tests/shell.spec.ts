import {expect,test,type Page} from "@playwright/test";

const identity={id:"11111111-1111-4111-8111-111111111111",tenantId:"22222222-2222-4222-8222-222222222222",username:"owner",mustChangePassword:false,isPlatformAdministrator:false};
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const title=(page:Page)=>page.getByRole("heading",{level:1});
async function portal(page:Page,me:object=identity){
  await page.route("**/api/admin/**",route=>new URL(route.request().url()).pathname.endsWith("/auth/me")
    ?route.fulfill({json:me}):route.fulfill({status:404}));
  await page.goto("/");
}

test("the header names the account and each page is titled after its section",async({page})=>{
  await portal(page);
  const header=page.getByRole("banner");
  await expect(header).toContainText("owner");
  await expect(header).toContainText("Organization administrator");
  await expect(header.getByRole("button",{name:"Sign out",exact:true})).toBeVisible();
  await expect(header.getByRole("button",{name:"Refresh session",exact:true})).toBeVisible();
  await expect(page.getByText("Signed in as",{exact:false})).toHaveCount(0);
  await expect(page.getByText("Your session is active.")).toHaveCount(0);
  await expect(title(page)).toHaveText("Overview");
  await button(page,"Domains section").click();
  await expect(title(page)).toHaveText("Domains");
  await button(page,"Sender groups section").click();
  await expect(title(page)).toHaveText("Sender groups");
});

test("navigation shows short labels, keeps meaningful names and marks the current page",async({page})=>{
  await portal(page);
  const navigation=page.getByRole("navigation",{name:"Administration sections",exact:true});
  await expect(navigation).toBeVisible();
  await expect(navigation.getByRole("button",{name:"Domains section",exact:true})).toHaveText("Domains");
  await expect(navigation.getByRole("button",{name:"API keys section",exact:true})).toHaveText("API keys");
  await expect(navigation).not.toContainText(/ section/i);
  await expect(button(page,"Overview section")).toHaveAttribute("aria-current","page");
  // Keyboard alone moves between sections.
  await button(page,"Domains section").focus();
  await page.keyboard.press("Enter");
  await expect(button(page,"Domains section")).toHaveAttribute("aria-current","page");
  await expect(button(page,"Overview section")).not.toHaveAttribute("aria-current","page");
  await expect(button(page,"Menu")).toHaveCount(0);
});

test("on a narrow screen the sections are behind a menu that closes after a choice",async({page})=>{
  await page.setViewportSize({width:360,height:740});
  await portal(page);
  await expect(title(page)).toHaveText("Overview");
  await expect(button(page,"Domains section")).toHaveCount(0);
  await expect(button(page,"Menu")).toHaveAttribute("aria-expanded","false");
  await button(page,"Menu").click();
  await expect(button(page,"Menu")).toHaveAttribute("aria-expanded","true");
  await button(page,"Domains section").click();
  await expect(title(page)).toHaveText("Domains");
  await expect(button(page,"Domains section")).toHaveCount(0);
  await expect(button(page,"Menu")).toHaveAttribute("aria-expanded","false");
  await expect(button(page,"Sign out")).toBeVisible();
  await button(page,"Menu").click();
  await button(page,"Audit section").focus();
  await page.keyboard.press("Escape");
  await expect(button(page,"Domains section")).toHaveCount(0);
  await expect(button(page,"Menu")).toBeFocused();
});

test("actions are not stretched across the page",async({page})=>{
  await portal(page);
  await button(page,"Domains section").click();
  for(const name of ["Refresh domains","Register domain","Sign out"]){
    const box=(await button(page,name).boundingBox())!;
    expect(box.width,name).toBeLessThan(260);
  }
});

test("copied goes back to copy after a moment",async({page,context})=>{
  await context.grantPermissions(["clipboard-read","clipboard-write"]);
  await portal(page);
  const copy=button(page,"Copy Current organization ID");
  await copy.click();
  await expect(copy).toHaveText("Copied");
  await expect(copy).toHaveText("Copy",{timeout:6000});
});

test("keyboard focus is visible",async({page})=>{
  await portal(page);
  await button(page,"Domains section").click();
  await expect(button(page,"Refresh domains")).toBeEnabled();
  await page.getByLabel("Domain name",{exact:true}).focus();
  await page.keyboard.press("Tab");
  await page.keyboard.press("Shift+Tab");
  await page.keyboard.press("Shift+Tab");
  const focused=page.locator(":focus");
  await expect(focused).toHaveText("Refresh domains");
  expect(await focused.evaluate(x=>getComputedStyle(x).outlineStyle)).toBe("solid");
});
