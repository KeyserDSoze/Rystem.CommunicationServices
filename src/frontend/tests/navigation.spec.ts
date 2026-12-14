import {test,expect} from "@playwright/test";
const identity={id:"11111111-1111-4111-8111-111111111111",tenantId:"22222222-2222-4222-8222-222222222222",username:"tenant",mustChangePassword:false,isPlatformAdministrator:false};
test("sections are scoped and discard inactive forms",async({page})=>{
 await page.route("**/api/admin/**",route=>route.fulfill({json:identity}));
 await page.goto("/");
 await expect(page.getByRole("button",{name:"Organizations section",exact:true})).toHaveCount(0);
 await page.getByRole("button",{name:"Domains section",exact:true}).click();
 await page.getByLabel("Domain name",{exact:true}).fill("draft.example.test");
 await page.getByRole("button",{name:"Overview section",exact:true}).click();
 await expect(page.getByLabel("Domain name",{exact:true})).toHaveCount(0);
 await page.getByRole("button",{name:"Domains section",exact:true}).click();
 await expect(page.getByLabel("Domain name",{exact:true})).toHaveValue("");
});
