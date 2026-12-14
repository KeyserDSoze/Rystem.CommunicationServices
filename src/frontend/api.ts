export interface Session {
  id: string;
  tenantId: string;
  username: string;
  mustChangePassword: boolean;
  isPlatformAdministrator: boolean;
}
export class ApiFailure extends Error {
  constructor(public readonly status: number) { super("Request refused"); }
}
const auth = "/api/admin/auth";
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

async function request(path: string, method: "GET" | "POST", body?: unknown, csrf?: string) {
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 15000);
  try {
    const headers: Record<string, string> = { Accept: "application/json" };
    if (method === "POST") {
      headers["Content-Type"] = "application/json";
      if (!csrf) throw new ApiFailure(400);
      headers["X-CSRF-TOKEN"] = csrf;
    }
    const response = await fetch(path, {
      method, headers, credentials: "same-origin", cache: "no-store",
      redirect: "error", signal: controller.signal,
      ...(method === "POST" ? { body: JSON.stringify(body) } : {})
    });
    if (!response.ok) throw new ApiFailure(response.status);
    if (response.status === 204) return null;
    return await response.json() as unknown;
  } catch (error) {
    if (error instanceof ApiFailure) throw error;
    throw new ApiFailure(0);
  } finally { clearTimeout(timeout); }
}
function session(value: unknown): Session {
  if (!value || typeof value !== "object") throw new ApiFailure(0);
  const x = value as Partial<Session>;
  if (typeof x.id !== "string" || !uuid.test(x.id) ||
      typeof x.tenantId !== "string" || !uuid.test(x.tenantId) ||
      typeof x.username !== "string" || typeof x.mustChangePassword !== "boolean" ||
      typeof x.isPlatformAdministrator !== "boolean") throw new ApiFailure(0);
  return { id: x.id, tenantId: x.tenantId, username: x.username,
    mustChangePassword: x.mustChangePassword, isPlatformAdministrator: x.isPlatformAdministrator };
}
async function token(): Promise<string> {
  const value = await request(auth + "/csrf", "GET") as { token?: unknown } | null;
  if (!value || typeof value.token !== "string" || !value.token || value.token.length > 4096)
    throw new ApiFailure(0);
  return value.token;
}
export async function currentSession(): Promise<Session | null> {
  try { return session(await request(auth + "/me", "GET")); }
  catch (error) {
    if (error instanceof ApiFailure && error.status === 401) return null;
    throw error;
  }
}
export async function login(username: string, password: string, tenantId: string): Promise<Session> {
  if (tenantId && !uuid.test(tenantId)) throw new ApiFailure(400);
  return session(await request(auth + "/login", "POST",
    { username, password, ...(tenantId ? { tenantId } : {}) }, await token()));
}
export async function changePassword(oldPassword: string, newPassword: string): Promise<void> {
  await request(auth + "/password", "POST", { oldPassword, newPassword }, await token());
}
export async function logout(): Promise<void> {
  await request(auth + "/logout", "POST", {}, await token());
}

export interface Domain {
  id: string; name: string; txtName: string; txtValue: string;
  verified: boolean; enabled: boolean; claimed: boolean;
}
function domain(value: unknown): Domain {
  if (!value || typeof value !== "object") throw new ApiFailure(0);
  const x = value as Partial<Domain>;
  if (typeof x.id !== "string" || !uuid.test(x.id) ||
      typeof x.name !== "string" || x.name.length > 253 ||
      typeof x.txtName !== "string" || x.txtName.length > 300 ||
      typeof x.txtValue !== "string" || x.txtValue.length > 512 ||
      typeof x.verified !== "boolean" || typeof x.enabled !== "boolean" ||
      typeof x.claimed !== "boolean") throw new ApiFailure(0);
  return {id:x.id,name:x.name,txtName:x.txtName,txtValue:x.txtValue,
    verified:x.verified,enabled:x.enabled,claimed:x.claimed};
}
const domains = "/api/admin/email/domains";
export async function listDomains(): Promise<Domain[]> {
  const values = await request(domains + "?limit=100", "GET");
  if (!Array.isArray(values) || values.length > 100) throw new ApiFailure(0);
  return values.map(domain);
}
export async function registerDomain(name:string): Promise<void> {
  await request(domains,"POST",{name},await token());
}
export async function verifyDomain(id:string): Promise<void> {
  if (!uuid.test(id)) throw new ApiFailure(400);
  await request(domains+"/"+id+"/verify","POST",{},await token());
}
export async function enableDomain(id:string,enabled:boolean): Promise<void> {
  if (!uuid.test(id)) throw new ApiFailure(400);
  await request(domains+"/"+id+"/enabled","POST",{enabled},await token());
}

export interface Sender { id:string; domainId:string; address:string; enabled:boolean; version:number }
function sender(value:unknown):Sender {
  if(!value||typeof value!=="object") throw new ApiFailure(0);
  const x=value as Partial<Sender>;
  if(typeof x.id!=="string"||!uuid.test(x.id)||typeof x.domainId!=="string"||!uuid.test(x.domainId)||
    typeof x.address!=="string"||x.address.length>254||typeof x.enabled!=="boolean"||
    typeof x.version!=="number"||!Number.isSafeInteger(x.version)||x.version<0) throw new ApiFailure(0);
  return {id:x.id,domainId:x.domainId,address:x.address,enabled:x.enabled,version:x.version};
}
const senders="/api/admin/email/senders";
export async function listSenders(after?:string):Promise<Sender[]> {
  if(after&&!uuid.test(after)) throw new ApiFailure(400);
  const x=await request(senders+"?limit=50"+(after?"&after="+after:""),"GET");
  if(!Array.isArray(x)||x.length>50) throw new ApiFailure(0);
  return x.map(sender);
}
export async function createSender(domainId:string,address:string):Promise<void> {
  if(!uuid.test(domainId)) throw new ApiFailure(400);
  await request(senders,"POST",{domainId,address},await token());
}
export async function enableSender(id:string,enabled:boolean):Promise<void> {
  if(!uuid.test(id)) throw new ApiFailure(400);
  await request(senders+"/"+id+"/enabled","POST",{enabled},await token());
}

export interface KeyMetadata { id:string; name:string; expiresAt:string; revokedAt:string|null; replacedBy:string|null }
function keyMetadata(value:unknown):KeyMetadata {
  if(!value||typeof value!=="object") throw new ApiFailure(0);
  const x=value as Partial<KeyMetadata>;
  if(typeof x.id!=="string"||!uuid.test(x.id)||typeof x.name!=="string"||x.name.length>128||
    typeof x.expiresAt!=="string"||x.expiresAt.length>64||!Number.isFinite(Date.parse(x.expiresAt))||
    !(x.revokedAt===null||typeof x.revokedAt==="string"&&x.revokedAt.length<=64&&Number.isFinite(Date.parse(x.revokedAt)))||
    !(x.replacedBy===null||typeof x.replacedBy==="string"&&uuid.test(x.replacedBy))) throw new ApiFailure(0);
  return {id:x.id,name:x.name,expiresAt:x.expiresAt,revokedAt:x.revokedAt,replacedBy:x.replacedBy};
}
const keys="/api/admin/email/api-keys";
export async function listKeys(after?:string):Promise<KeyMetadata[]> {
  if(after&&!uuid.test(after)) throw new ApiFailure(400);
  const x=await request(keys+"?limit=50"+(after?"&after="+after:""),"GET");
  if(!Array.isArray(x)||x.length>50) throw new ApiFailure(0);
  return x.map(keyMetadata);
}
export async function revokeKey(id:string):Promise<void> {
  if(!uuid.test(id)) throw new ApiFailure(400);
  await request(keys+"/"+id+"/revoke","POST",{},await token());
}

export const validAdminName=(name:string)=>name.length>=1&&name.length<=80&&/^[A-Za-z0-9](?:[A-Za-z0-9 ._-]*[A-Za-z0-9])?$/.test(name);
const nonemptyId=(id:unknown):id is string=>typeof id==="string"&&uuid.test(id)&&id!=="00000000-0000-0000-0000-000000000000";
export interface SenderGroup { id:string; name:string; enabled:boolean; version:number; senderIds:string[] }
function senderGroup(value:unknown):SenderGroup {
  if(!value||typeof value!=="object") throw new ApiFailure(0);
  const x=value as Partial<SenderGroup>;
  if(!nonemptyId(x.id)||typeof x.name!=="string"||!validAdminName(x.name)||
    typeof x.enabled!=="boolean"||typeof x.version!=="number"||!Number.isSafeInteger(x.version)||x.version<0||
    !Array.isArray(x.senderIds)||x.senderIds.length>100||!x.senderIds.every(nonemptyId)||
    new Set(x.senderIds.map(id=>id.toLowerCase())).size!==x.senderIds.length) throw new ApiFailure(0);
  return {id:x.id,name:x.name,enabled:x.enabled,version:x.version,senderIds:[...x.senderIds]};
}
const groups="/api/admin/email/sender-groups";
export async function listGroups(after?:string):Promise<SenderGroup[]> {
  if(after&&!nonemptyId(after)) throw new ApiFailure(400);
  const x=await request(groups+"?limit=50"+(after?"&after="+after:""),"GET");
  if(!Array.isArray(x)||x.length>50) throw new ApiFailure(0);
  return x.map(senderGroup);
}
export async function createGroup(name:string):Promise<SenderGroup> {
  if(!validAdminName(name)) throw new ApiFailure(400);
  return senderGroup(await request(groups,"POST",{name},await token()));
}
async function groupMutation(id:string,path:string,expectedVersion:number,body:object):Promise<SenderGroup> {
  if(!nonemptyId(id)||!Number.isSafeInteger(expectedVersion)||expectedVersion<0) throw new ApiFailure(400);
  const result=senderGroup(await request(groups+"/"+id+path,"POST",{...body,expectedVersion},await token()));
  if(result.id!==id||result.version<expectedVersion) throw new ApiFailure(0);
  return result;
}
export function enableGroup(id:string,enabled:boolean,expectedVersion:number):Promise<SenderGroup> {
  return groupMutation(id,"/enabled",expectedVersion,{enabled});
}
export function setGroupMember(id:string,senderId:string,included:boolean,expectedVersion:number):Promise<SenderGroup> {
  if(!nonemptyId(senderId)) throw new ApiFailure(400);
  return groupMutation(id,"/members/"+senderId,expectedVersion,{included});
}
