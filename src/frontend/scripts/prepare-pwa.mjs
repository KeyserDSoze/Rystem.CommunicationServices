import {readFile,writeFile,mkdir,copyFile} from "node:fs/promises";
import {deflateSync} from "node:zlib";
import {fileURLToPath} from "node:url";
import {join} from "node:path";
const root=fileURLToPath(new URL("../",import.meta.url));
const dist=join(root,"dist"),out=join(dist,"pwa");
const htmlPath=join(dist,"index.html");
const html=await readFile(htmlPath,"utf8");
if(!/<\/head\s*>/i.test(html)||/\/pwa\/manifest\.webmanifest/.test(html))
  throw new Error("Unexpected Expo HTML export");
await mkdir(out,{recursive:true});
await copyFile(join(root,"pwa","manifest.webmanifest"),join(out,"manifest.webmanifest"));
await copyFile(join(root,"pwa","register.js"),join(out,"register.js"));
await copyFile(join(root,"pwa","sw.js"),join(dist,"sw.js"));
// Deterministic RGB PNG icons, no external image/font or package dependency.
function chunk(type,data){
 const name=Buffer.from(type,"ascii"),payload=Buffer.concat([name,data]);
 let crc=0xffffffff;
 for(const byte of payload){crc^=byte;for(let i=0;i<8;i++)crc=(crc>>>1)^((crc&1)?0xedb88320:0);}
 const head=Buffer.alloc(4),tail=Buffer.alloc(4);
 head.writeUInt32BE(data.length);tail.writeUInt32BE((crc^0xffffffff)>>>0);
 return Buffer.concat([head,payload,tail]);
}
function icon(size){
 const header=Buffer.alloc(13);header.writeUInt32BE(size,0);header.writeUInt32BE(size,4);header[8]=8;header[9]=2;
 const rows=Buffer.alloc(size*(1+3*size));
 for(let y=0;y<size;y++)for(let x=0;x<size;x++){
   const u=(x+.5)/size,v=(y+.5)/size;
   // Stylized envelope in mask-safe central area.
   const inside=u>=.22&&u<=.78&&v>=.31&&v<=.69;
   const edge=inside&&(u<.25||u>.75||v<.34||v>.66||
     Math.abs(v-(.34+.20*(1-Math.abs(2*(u-.5)/.56))))<.018);
   const pixel=edge?[248,250,252]:inside?[42,91,130]:[23,32,51];
   const offset=y*(1+3*size)+1+3*x;rows.set(pixel,offset);
 }
 return Buffer.concat([Buffer.from([137,80,78,71,13,10,26,10]),chunk("IHDR",header),chunk("IDAT",deflateSync(rows)),chunk("IEND",Buffer.alloc(0))]);
}
for(const size of [192,512])await writeFile(join(out,"icon-"+size+".png"),icon(size));
await writeFile(htmlPath,html.replace(/<\/head\s*>/i,
 '<link rel="manifest" href="/pwa/manifest.webmanifest">\n<meta name="theme-color" content="#172033">\n<link rel="apple-touch-icon" href="/pwa/icon-192.png">\n<script src="/pwa/register.js" defer></script>\n</head>'));
