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
    // Trust this run's edge key only; nothing is installed and no other error is ignored.
    launchOptions:{args:["--ignore-certificate-errors-spki-list="+info.spkiPin]}},
  projects:[{name:"portal",testMatch:/portal\.spec\.ts/},
    {name:"send",testMatch:/send\.spec\.ts/,dependencies:["portal"]},
    {name:"setup",testMatch:/setup\.spec\.ts/,dependencies:["portal"]},
    {name:"apply",testMatch:/dns-apply\.spec\.ts/,dependencies:["portal"]},
    {name:"mail",testMatch:/mail\.spec\.ts/,dependencies:["portal"]},
    // Last: it moves the platform organization from the relay to direct delivery.
    {name:"direct",testMatch:/direct\.spec\.ts/,dependencies:["send","setup","apply","mail"]}]
});
