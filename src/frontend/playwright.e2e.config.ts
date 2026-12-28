import {defineConfig,devices} from "@playwright/test";
import {info,state} from "./e2e/stack";

// Against the running local stack of tools/e2e/stack.py, never against intercepted answers.
// tools/e2e/run-portal-e2e.sh starts a stack, runs this and removes it.
export default defineConfig({
  testDir:"./e2e",workers:1,fullyParallel:false,timeout:180000,expect:{timeout:15000},
  reporter:[["list"]],
  // Failure artifacts can show page content: keep them with the run's secrets, which are deleted.
  outputDir:state+"/results",
  use:{baseURL:`https://${info.host}:${info.adminPort}`,trace:"off",screenshot:"off",video:"off",
    ...devices["Desktop Chrome"],permissions:["clipboard-read","clipboard-write"],
    // Trust this run's edge key only; nothing is installed and no other error is ignored. The stack's identity
    // provider has a name that only the stack resolves.
    launchOptions:{args:["--ignore-certificate-errors-spki-list="+info.spkiPin,
      `--host-resolver-rules=MAP id.rystem-e2e-bounce.org:8443 127.0.0.1:${info.idpPort}`]}},
  projects:[{name:"portal",testMatch:/portal\.spec\.ts/},
    {name:"send",testMatch:/send\.spec\.ts/,dependencies:["portal"]},
    {name:"setup",testMatch:/setup\.spec\.ts/,dependencies:["portal"]},
    {name:"apply",testMatch:/dns-apply\.spec\.ts/,dependencies:["portal"]},
    {name:"mail",testMatch:/mail\.spec\.ts/,dependencies:["portal"]},
    {name:"userpage",testMatch:/user-page\.spec\.ts/,dependencies:["mail"]},
    // Sends through the platform relay the send journey saves.
    {name:"marketplace",testMatch:/marketplace\.spec\.ts/,dependencies:["send"]},
    {name:"services",testMatch:/services\.spec\.ts/,dependencies:["send"]},
    {name:"limits",testMatch:/limits\.spec\.ts/,dependencies:["send"]},
    {name:"webhooks",testMatch:/webhooks\.spec\.ts/,dependencies:["send"]},
    // After the mail journey, which counts the objects of the content store both use.
    {name:"attachments",testMatch:/attachments\.spec\.ts/,dependencies:["send","mail"]},
    // It stops the services, destroys the database and the stored content and restores both.
    {name:"restore",testMatch:/restore\.spec\.ts/,dependencies:["attachments","userpage","marketplace","services","limits","webhooks","apply","setup"]},
    // Last: it moves the platform organization from the relay to direct delivery.
    {name:"direct",testMatch:/direct\.spec\.ts/,dependencies:["send","setup","apply","userpage","marketplace","services","limits","webhooks","attachments","restore"]}]
});
