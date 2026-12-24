// One loopback origin for development: /api goes to the local backend, everything else to Expo.
import http from "node:http";
import net from "node:net";
import {spawn} from "node:child_process";
import {createRequire} from "node:module";
import {fileURLToPath} from "node:url";

const loopback="127.0.0.1";
const isApi=url=>url==="/api"||url.startsWith("/api/");

export function startDevServer({apiPort=8081,webPort=8082,port=8090}={}){
  // The backend trusts its own host name and the proxy writes it, so the names that reach the
  // proxy are checked here: a foreign name resolving to this machine gets nothing.
  const own=request=>{
    const bound=server.address().port;
    return [loopback+":"+bound,"localhost:"+bound].includes(request.headers.host??"");
  };
  const foreignOrigin=request=>{
    const origin=request.headers.origin;
    return origin!==undefined&&origin!=="http://"+request.headers.host;
  };
  const target=request=>{
    const upstream=isApi(request.url)?apiPort:webPort;
    const headers={...request.headers,host:loopback+":"+upstream};
    // Expo compares the origin with the host it serves.
    if(headers.origin!==undefined&&!isApi(request.url))headers.origin="http://"+headers.host;
    return {host:loopback,port:upstream,path:request.url,method:request.method,headers};
  };
  const refuse=(response,status)=>{response.writeHead(status,{"Content-Length":0});response.end();};

  const server=http.createServer((request,response)=>{
    if(!own(request))return refuse(response,421);
    if(foreignOrigin(request))return refuse(response,403);
    const forward=http.request(target(request),answer=>{
      response.writeHead(answer.statusCode,answer.rawHeaders);
      answer.pipe(response);
    });
    forward.on("error",()=>{if(!response.headersSent)refuse(response,502);else response.destroy();});
    response.on("close",()=>forward.destroy());
    request.pipe(forward);
  });
  server.on("upgrade",(request,socket,head)=>{
    socket.on("error",()=>{});
    if(!own(request)||foreignOrigin(request))return socket.destroy();
    const options=target(request);
    const upstream=net.connect(options.port,options.host,()=>{
      upstream.write(`${request.method} ${request.url} HTTP/1.1\r\n`+
        Object.entries(options.headers).map(([name,value])=>`${name}: ${value}\r\n`).join("")+"\r\n");
      if(head.length)upstream.write(head);
      upstream.pipe(socket);
      socket.pipe(upstream);
    });
    upstream.on("error",()=>socket.destroy());
    socket.on("close",()=>upstream.destroy());
    upstream.on("close",()=>socket.destroy());
  });
  return server.listen(port,loopback);
}

/** Expo would otherwise listen on every interface and offer the development bundle to the network. */
// Run by Node directly: a wrapper such as npx would leave Expo running when this process stops.
export const expoCommand=environment=>({command:process.execPath,
  args:[createRequire(import.meta.url).resolve("expo/bin/cli"),"start","--web","--localhost","--port","8082"],
  env:{...environment,BROWSER:"none",NODE_OPTIONS:[environment.NODE_OPTIONS,"--dns-result-order=ipv4first"].filter(Boolean).join(" ")}});

if(process.argv[1]===fileURLToPath(import.meta.url)){
  const port=Number(process.env.RYSTEM_DEV_PORT??8090);
  const root=fileURLToPath(new URL("../",import.meta.url));
  const {command,args,env}=expoCommand(process.env);
  const expo=spawn(command,args,{cwd:root,stdio:"inherit",env});
  const server=startDevServer({port});
  server.on("error",error=>{console.error("Development proxy cannot listen: "+error.code);expo.kill();process.exitCode=1;});
  server.on("listening",()=>console.log("Portal: http://127.0.0.1:"+port+"  (API /api -> http://127.0.0.1:8081)"));
  const stop=()=>{expo.kill();server.close();server.closeAllConnections();};
  process.on("SIGINT",stop);
  process.on("SIGTERM",stop);
  expo.on("exit",code=>{server.close();server.closeAllConnections();process.exitCode=code??0;});
}
