import {test,expect} from "@playwright/test";
test("online-only install metadata and worker never cache API responses",async({page,request})=>{
 const manifest=await request.get("/pwa/manifest.webmanifest");
 expect(manifest.ok()).toBe(true);
 const data=await manifest.json();
 expect(data).toMatchObject({start_url:"/",scope:"/",display:"standalone"});
 for(const size of [192,512]){
   const icon=await request.get("/pwa/icon-"+size+".png");
   expect(icon.ok()).toBe(true);
   const bytes=await icon.body();
   expect(bytes.subarray(0,8)).toEqual(Buffer.from([137,80,78,71,13,10,26,10]));
   expect(bytes.readUInt32BE(16)).toBe(size);expect(bytes.readUInt32BE(20)).toBe(size);
 }
 await page.route("**/api/admin/auth/me",route=>route.fulfill({status:401,headers:{"cache-control":"no-store"}}));
 await page.goto("/");
 await expect(page.locator('link[rel="manifest"]')).toHaveAttribute("href","/pwa/manifest.webmanifest");
 await expect.poll(()=>page.evaluate(async()=>!!(await navigator.serviceWorker.getRegistration("/"))?.active)).toBe(true);
 expect(await page.evaluate(()=>caches.keys())).toEqual([]);
 await page.unroute("**/api/admin/auth/me");
 await page.context().setOffline(true);
 try{
   const failed=await page.evaluate(async()=>{try{await fetch("/api/admin/auth/me",{cache:"no-store"});return false;}catch{return true;}});
   expect(await page.evaluate(()=>caches.keys())).toEqual([]);
   expect(failed).toBe(true);
 }finally{await page.context().setOffline(false);}
});
