import assert from "node:assert/strict";
import {once} from "node:events";
import http from "node:http";
import net from "node:net";
import {after, before, test} from "node:test";
import {expoCommand,startDevServer} from "./dev-server.mjs";

const seen=[];
function upstream(name){
  const server=http.createServer((request,response)=>{
    const chunks=[];
    request.on("data",chunk=>chunks.push(chunk));
    request.on("end",()=>{
      seen.push({name,url:request.url,method:request.method,headers:request.headers,body:Buffer.concat(chunks).toString()});
      response.setHeader("Set-Cookie",["rystem-dev-session=synthetic; path=/","rystem-dev-device=synthetic; path=/"]);
      response.writeHead(201,{"Content-Type":"text/plain"});
      response.end(name);
    });
  });
  server.on("upgrade",(request,socket,head)=>{
    seen.push({name,url:request.url,headers:request.headers,upgrade:true});
    socket.write("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n");
    if(head.length)socket.write(head);
    socket.on("data",data=>socket.write(data));
    socket.on("error",()=>{});
    socket.on("end",()=>socket.end());
  });
  return server;
}
async function listen(server){
  server.listen(0,"127.0.0.1");
  await once(server,"listening");
  return server.address().port;
}
async function start(apiPort,webPort){
  const server=startDevServer({apiPort,webPort,port:0});
  await once(server,"listening");
  return server;
}

let api,web,proxy,port,apiPort,webPort;
before(async()=>{
  api=upstream("api");web=upstream("web");
  apiPort=await listen(api);webPort=await listen(web);
  proxy=await start(apiPort,webPort);
  port=proxy.address().port;
});
after(()=>{for(const server of [proxy,api,web]){server.closeAllConnections?.();server.close();}});

function send(path,{method="GET",headers={},body}={}){
  return new Promise((resolve,reject)=>{
    const request=http.request({host:"127.0.0.1",port,path,method,headers},response=>{
      const chunks=[];
      response.on("data",chunk=>chunks.push(chunk));
      response.on("end",()=>resolve({status:response.statusCode,headers:response.headers,body:Buffer.concat(chunks).toString()}));
    });
    request.on("error",reject);
    request.end(body);
  });
}

test("API requests reach the backend with the host it expects",async()=>{
  const result=await send("/api/admin/auth/login?x=1",{method:"POST",body:"{\"a\":1}",
    headers:{"Content-Type":"application/json","X-CSRF-TOKEN":"synthetic",Cookie:"a=b"}});
  assert.equal(result.status,201);
  assert.equal(result.body,"api");
  assert.equal(result.headers["set-cookie"].length,2);
  const got=seen.at(-1);
  assert.equal(got.url,"/api/admin/auth/login?x=1");
  assert.equal(got.method,"POST");
  assert.equal(got.body,"{\"a\":1}");
  assert.equal(got.headers.host,"127.0.0.1:"+apiPort);
  assert.equal(got.headers.cookie,"a=b");
  assert.equal(got.headers["x-csrf-token"],"synthetic");
});

test("everything else reaches the web server",async()=>{
  for(const path of ["/","/index.ts.bundle?platform=web","/apix","/assets/a.png"]){
    const result=await send(path);
    assert.equal(result.body,"web",path);
    assert.equal(seen.at(-1).url,path);
    assert.equal(seen.at(-1).headers.host,"127.0.0.1:"+webPort);
  }
});

test("live reload connections are upgraded",async()=>{
  const socket=net.connect(port,"127.0.0.1");
  await once(socket,"connect");
  socket.write(`GET /hot HTTP/1.1\r\nHost: 127.0.0.1:${port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nOrigin: http://127.0.0.1:${port}\r\n\r\n`);
  let received="";
  socket.on("data",data=>{received+=data;});
  while(!received.includes("101"))await once(socket,"data");
  socket.write("ping");
  while(!received.includes("ping"))await once(socket,"data");
  const got=seen.at(-1);
  assert.equal(got.name,"web");
  assert.equal(got.url,"/hot");
  assert.equal(got.headers.host,"127.0.0.1:"+webPort);
  assert.equal(got.headers.origin,"http://127.0.0.1:"+webPort);
  socket.destroy();
});

// The backend trusts its own host name in development, and the proxy writes it: another
// site's name pointed at this machine must not get through.
test("a foreign host name is refused",async()=>{
  const count=seen.length;
  for(const host of ["evil.example","127.0.0.1.evil.example:"+port,"127.0.0.1:1"]){
    const result=await send("/api/admin/auth/csrf",{headers:{Host:host}});
    assert.equal(result.status,421,host);
  }
  assert.equal((await send("/",{headers:{Host:"localhost:"+port}})).status,201);
  assert.equal(seen.length,count+1);
});

test("a request from another site is refused",async()=>{
  const count=seen.length;
  const result=await send("/api/admin/auth/login",{method:"POST",headers:{Origin:"https://evil.example"}});
  assert.equal(result.status,403);
  assert.equal(seen.length,count);
});

test("a stopped backend answers 502 without details",async()=>{
  const stopped=await start(1,webPort);
  const other=stopped.address().port;
  const status=await new Promise((resolve,reject)=>{
    http.get({host:"127.0.0.1",port:other,path:"/api/health"},response=>{response.resume();resolve(response.statusCode);}).on("error",reject);
  });
  assert.equal(status,502);
  stopped.close();
});

test("the proxy listens on loopback only",async()=>{
  const server=await start(apiPort,webPort);
  assert.equal(server.address().address,"127.0.0.1");
  server.close();
});

test("Expo is started on loopback only, on the address the proxy dials",()=>{
  const {command,args,env}=expoCommand({PATH:"/usr/bin",NODE_OPTIONS:"--max-old-space-size=4096"});
  // Expo's own program, with no npx or shell in between: stopping it must stop Expo.
  assert.equal(command,process.execPath);
  assert.match(args[0],/node_modules[\\/]expo[\\/]bin[\\/]cli$/);
  assert.deepEqual(args.slice(1),["start","--web","--localhost","--port","8082"]);
  // Expo binds the name "localhost": resolve it to IPv4.
  assert.equal(env.NODE_OPTIONS,"--max-old-space-size=4096 --dns-result-order=ipv4first");
  assert.equal(env.BROWSER,"none");
  assert.equal(env.PATH,"/usr/bin");
});
