export interface Session {
  id: string;
  tenantId: string;
  username: string;
  mustChangePassword: boolean;
  isPlatformAdministrator: boolean;
  mfaEnrollmentRequired: boolean;
  mfaVerified?: boolean;
  /** An account of Microsoft Entra ID has no password. */
  provider?: "entra" | "password";
  /** Only where the marketplace is on: whether this organization has a subscription. */
  marketplace?: { subscription: boolean };
  /** Only where webhooks are on. */
  webhooks?: boolean;
}
// The closed list of AdminError.cs. Anything else in a response body is ignored.
export const errorCodes = ["already_exists","conflict","consent_required","content_check_unavailable","content_rejected","csrf_invalid","direct_preflight_required","direct_unavailable","dns_record_missing","dns_unavailable",
  "dns_account_credential","dns_apply_blocked","dns_connection_unusable","dns_plan_expired","dns_not_reversible","dns_provider_unavailable","dns_zone_not_assigned","dns_zone_unrelated",
  "domain_not_allowed","domain_not_verified","domain_unavailable","feature_disabled","forbidden","idempotency_conflict","invalid_credentials",
  "invalid_rendered_subject","invalid_request","invalid_template","invalid_template_variable","invalid_template_variables","last_administrator","limit_reached","method_not_allowed","mfa_invalid","mfa_required","missing_template_variable","not_found","password_rejected",
  "mail_address_invalid","mail_address_reserved","mail_domain_in_use","mail_host_missing","mail_mailbox_held","mail_mailbox_in_use",
  "mail_mx_not_ready","mail_notice_unavailable","mail_postmaster_required","mail_user_without_mailbox",
  "recipient_invalid","recipient_suppressed","replay_quota_exceeded","replay_running","replay_too_large",
  "relay_address_not_allowed","relay_host_invalid","relay_password_required","relay_port_not_allowed","relay_required",
  "request_too_large","return_path_unavailable","sender_address_invalid","sender_domain_not_ready","sender_not_ready","sending_on_hold",
  "sending_limit_reached","sending_paused",
  "service_archived",
  "subscription_inactive",
  "template_rendered_empty","template_rendered_too_large","template_sender_not_allowed","template_unavailable",
  "test_limit_reached","throttled","too_many_recipients","transport_not_allowed","transport_not_configured","unauthorized",
  "unexpected","version_conflict","webhook_delivery_pending","webhook_inactive","webhook_url_not_allowed"] as const;
export type ErrorCode = typeof errorCodes[number];
/** Where a template is wrong, or which variable does not fit. Names only, never values. */
export interface FailureDetail { variable?: string; part?: "subject" | "html" | "text"; line?: number; column?: number; reason?: string }
export class ApiFailure extends Error {
  constructor(public readonly status: number, public readonly code?: ErrorCode, public readonly retryAfter?: number,
    public readonly detail?: FailureDetail) { super("Request refused"); }
}
const position = (x: unknown) => typeof x === "number" && Number.isSafeInteger(x) && x > 0 ? x : undefined;
async function refusal(response: Response): Promise<{ code?: ErrorCode; detail?: FailureDetail }> {
  try {
    const body = await response.json() as { code?: unknown; variable?: unknown; part?: unknown; line?: unknown; column?: unknown; reason?: unknown } | null;
    const code = errorCodes.find(code => code === body?.code);
    if (code === "missing_template_variable" || code === "invalid_template_variable")
      return { code, detail: typeof body?.variable === "string" && /^[A-Za-z0-9_.]{1,600}$/.test(body.variable) ? { variable: body.variable } : undefined };
    if (code === "invalid_template" && (body?.part === "subject" || body?.part === "html" || body?.part === "text"))
      return { code, detail: { part: body.part, line: position(body.line), column: position(body.column),
        reason: typeof body.reason === "string" && /^[a-z_]{1,64}$/.test(body.reason) ? body.reason : undefined } };
    return { code };
  } catch { return {}; }
}
const auth = "/api/admin/auth";
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

// A null token is only for the mail settings page before it has a session.
async function request(path: string, method: "GET" | "POST", body?: unknown, csrf?: string | null) {
  // Anything may be different after a change: a read on its way is not shared any more.
  if (method === "POST") pendingReadiness = null;
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 15000);
  try {
    const headers: Record<string, string> = { Accept: "application/json" };
    if (method === "POST") {
      headers["Content-Type"] = "application/json";
      if (csrf !== null) {
        if (!csrf) throw new ApiFailure(400);
        headers["X-CSRF-TOKEN"] = csrf;
      }
    }
    const response = await fetch(path, {
      method, headers, credentials: "same-origin", cache: "no-store",
      redirect: "error", signal: controller.signal,
      ...(method === "POST" ? { body: JSON.stringify(body) } : {})
    });
    if (!response.ok) {
      const retry = Number(response.headers.get("Retry-After") ?? undefined);
      const refused = await refusal(response);
      throw new ApiFailure(response.status, refused.code, Number.isSafeInteger(retry) && retry > 0 ? retry : undefined, refused.detail);
    }
    if (response.status === 204) return null;
    const text = await response.text();
    // 202 Accepted may have nothing to say.
    return response.status === 202 && text === "" ? null : JSON.parse(text) as unknown;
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
      typeof x.isPlatformAdministrator !== "boolean" ||
      !["boolean", "undefined"].includes(typeof x.mfaEnrollmentRequired) ||
      !["boolean", "undefined"].includes(typeof x.mfaVerified) ||
      ![undefined, "entra", "password"].includes(x.provider) ||
      !(x.marketplace === undefined || typeof x.marketplace?.subscription === "boolean") ||
      !["boolean", "undefined"].includes(typeof x.webhooks)) throw new ApiFailure(0);
  return { id: x.id, tenantId: x.tenantId, username: x.username,
    mustChangePassword: x.mustChangePassword, isPlatformAdministrator: x.isPlatformAdministrator,
    mfaEnrollmentRequired: x.mfaEnrollmentRequired === true, mfaVerified: x.mfaVerified,
    provider: x.provider ?? "password",
    ...(x.marketplace ? { marketplace: { subscription: x.marketplace.subscription } } : {}),
    ...(x.webhooks ? { webhooks: true } : {}) };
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
export async function login(username: string, password: string, tenantId: string, code?: string): Promise<Session> {
  if (tenantId && !uuid.test(tenantId)) throw new ApiFailure(400);
  return session(await request(auth + "/login", "POST",
    { username, password, ...(tenantId ? { tenantId } : {}), ...(code ? { code } : {}) }, await token()));
}
export interface SecondFactorKey { secret: string; uri: string }
const mfa = auth + "/mfa";
function recoveryCodes(value: unknown): string[] {
  const codes = (value as { recoveryCodes?: unknown } | null)?.recoveryCodes;
  if (!Array.isArray(codes) || codes.length !== 10 ||
      !codes.every(x => typeof x === "string" && /^[A-Z2-7]{4}(-[A-Z2-7]{4}){3}$/.test(x))) throw new ApiFailure(0);
  return codes as string[];
}
export async function secondFactorStatus(): Promise<{ enrolled: boolean; recoveryCodesRemaining: number }> {
  const x = await request(mfa, "GET") as { enrolled?: unknown; recoveryCodesRemaining?: unknown } | null;
  if (!x || typeof x.enrolled !== "boolean" || typeof x.recoveryCodesRemaining !== "number" ||
      !Number.isSafeInteger(x.recoveryCodesRemaining) || x.recoveryCodesRemaining < 0) throw new ApiFailure(0);
  return { enrolled: x.enrolled, recoveryCodesRemaining: x.recoveryCodesRemaining };
}
// The password and code are needed only to replace a factor already in use.
export async function startSecondFactor(password?: string, code?: string): Promise<SecondFactorKey> {
  const x = await request(mfa + "/enrollment", "POST", { password, code }, await token()) as { secret?: unknown; uri?: unknown } | null;
  if (!x || typeof x.secret !== "string" || !/^[A-Z2-7]{16,128}$/.test(x.secret) ||
      typeof x.uri !== "string" || !x.uri.startsWith("otpauth://totp/") || x.uri.length > 512) throw new ApiFailure(0);
  return { secret: x.secret, uri: x.uri };
}
export async function confirmSecondFactor(code: string): Promise<string[]> {
  return recoveryCodes(await request(mfa + "/confirm", "POST", { code }, await token()));
}
export async function newRecoveryCodes(password: string | undefined, code: string): Promise<string[]> {
  return recoveryCodes(await request(mfa + "/recovery-codes", "POST", { password, code }, await token()));
}
export async function changePassword(oldPassword: string, newPassword: string): Promise<void> {
  await request(auth + "/password", "POST", { oldPassword, newPassword }, await token());
}
export async function logout(): Promise<void> {
  await request(auth + "/logout", "POST", {}, await token());
}

/** The service something belongs to. A server from before services says none. */
export interface Scoped { serviceId?: string }
const serviceOf=(x:unknown):Scoped=>{
  if(x===undefined)return {};
  if(!nonemptyId(x))throw new ApiFailure(0);
  return {serviceId:x};
};
/** The query that narrows a list to one service; none is all of them. */
const ofService=(serviceId:string|undefined,separator:"?"|"&"="&")=>{
  if(serviceId===undefined)return "";
  if(!nonemptyId(serviceId))throw new ApiFailure(400);
  return separator+"serviceId="+serviceId;
};
const into=(serviceId:string|undefined)=>serviceId===undefined?{}:{serviceId};

export interface Domain extends Scoped {
  id: string; name: string; txtName: string; txtValue: string;
  verified: boolean; verifiedUntil: string|null; enabled: boolean; claimed: boolean;
}
function domain(value: unknown): Domain {
  if (!value || typeof value !== "object") throw new ApiFailure(0);
  const x = value as Partial<Domain>;
  if (typeof x.id !== "string" || !uuid.test(x.id) ||
      typeof x.name !== "string" || x.name.length > 253 ||
      typeof x.txtName !== "string" || x.txtName.length > 300 ||
      typeof x.txtValue !== "string" || x.txtValue.length > 512 ||
      typeof x.verified !== "boolean" || typeof x.enabled !== "boolean" ||
      typeof x.claimed !== "boolean" ||
      !(x.verifiedUntil === null || validDate(x.verifiedUntil))) throw new ApiFailure(0);
  return {id:x.id,name:x.name,txtName:x.txtName,txtValue:x.txtValue,
    verified:x.verified,verifiedUntil:x.verifiedUntil,enabled:x.enabled,claimed:x.claimed,...serviceOf(x.serviceId)};
}
const domains = "/api/admin/email/domains";
export async function listDomains(serviceId?:string): Promise<Domain[]> {
  const values = await request(domains + "?limit=100" + ofService(serviceId), "GET");
  if (!Array.isArray(values) || values.length > 100) throw new ApiFailure(0);
  return values.map(domain);
}
export async function registerDomain(name:string,serviceId?:string): Promise<void> {
  await request(domains,"POST",{name,...into(serviceId)},await token());
}
export async function verifyDomain(id:string): Promise<void> {
  if (!uuid.test(id)) throw new ApiFailure(400);
  await request(domains+"/"+id+"/verify","POST",{},await token());
}
export async function enableDomain(id:string,enabled:boolean): Promise<void> {
  if (!uuid.test(id)) throw new ApiFailure(400);
  await request(domains+"/"+id+"/enabled","POST",{enabled},await token());
}

export interface Sender extends Scoped { id:string; domainId:string; address:string; enabled:boolean; version:number; displayName:string|null; profileVersion:number }
function sender(value:unknown):Sender {
  if(!value||typeof value!=="object") throw new ApiFailure(0);
  const x=value as Partial<Sender>;
  if(typeof x.id!=="string"||!uuid.test(x.id)||typeof x.domainId!=="string"||!uuid.test(x.domainId)||
    typeof x.address!=="string"||x.address.length>254||typeof x.enabled!=="boolean"||
    typeof x.version!=="number"||!Number.isSafeInteger(x.version)||x.version<0||
    (x.displayName!==null&&(typeof x.displayName!=="string"||!x.displayName||x.displayName.length>200))||
    typeof x.profileVersion!=="number"||!Number.isSafeInteger(x.profileVersion)||x.profileVersion<0) throw new ApiFailure(0);
  return {id:x.id,domainId:x.domainId,address:x.address,enabled:x.enabled,version:x.version,
    displayName:x.displayName,profileVersion:x.profileVersion,...serviceOf(x.serviceId)};
}
const senders="/api/admin/email/senders";
export async function listSenders(after?:string,serviceId?:string):Promise<Sender[]> {
  if(after&&!uuid.test(after)) throw new ApiFailure(400);
  const x=await request(senders+"?limit=50"+(after?"&after="+after:"")+ofService(serviceId),"GET");
  if(!Array.isArray(x)||x.length>50) throw new ApiFailure(0);
  return x.map(sender);
}
export async function createSender(domainId:string,address:string,displayName:string):Promise<void> {
  if(!uuid.test(domainId)) throw new ApiFailure(400);
  await request(senders,"POST",{domainId,address,...(displayName.trim()?{displayName}:{})},await token());
}
export async function renameSender(id:string,displayName:string|null,expectedVersion:number):Promise<void> {
  if(!uuid.test(id)) throw new ApiFailure(400);
  await request(senders+"/"+id+"/display-name","POST",{displayName,expectedVersion},await token());
}
export async function enableSender(id:string,enabled:boolean):Promise<void> {
  if(!uuid.test(id)) throw new ApiFailure(400);
  await request(senders+"/"+id+"/enabled","POST",{enabled},await token());
}

export interface KeyGrant { action:"email.send"; target:"sender"|"group"; targetId:string }
export interface KeyMetadata extends Scoped { id:string; name:string; createdAt:string; expiresAt:string; revokedAt:string|null; replacedBy:string|null; grants:KeyGrant[] }
const validDate=(x:unknown):x is string=>typeof x==="string"&&x.length<=64&&Number.isFinite(Date.parse(x));
function keyGrants(value:unknown):KeyGrant[] {
  if(!Array.isArray(value)||value.length<1||value.length>100) throw new ApiFailure(0);
  const grants=value.map((entry:unknown):KeyGrant=>{
    if(!entry||typeof entry!=="object") throw new ApiFailure(0);
    const x=entry as Partial<KeyGrant>;
    if(x.action!=="email.send"||(x.target!=="sender"&&x.target!=="group")||!nonemptyId(x.targetId)) throw new ApiFailure(0);
    return {action:x.action,target:x.target,targetId:x.targetId};
  });
  if(new Set(grants.map(g=>g.target+":"+g.targetId.toLowerCase())).size!==grants.length) throw new ApiFailure(0);
  return grants;
}
function keyMetadata(value:unknown):KeyMetadata {
  if(!value||typeof value!=="object") throw new ApiFailure(0);
  const x=value as Partial<KeyMetadata>;
  if(!nonemptyId(x.id)||typeof x.name!=="string"||!validAdminName(x.name)||
    !validDate(x.createdAt)||!validDate(x.expiresAt)||!(x.revokedAt===null||validDate(x.revokedAt))||
    !(x.replacedBy===null||nonemptyId(x.replacedBy))) throw new ApiFailure(0);
  return {id:x.id,name:x.name,createdAt:x.createdAt,expiresAt:x.expiresAt,revokedAt:x.revokedAt,replacedBy:x.replacedBy,grants:keyGrants(x.grants),
    ...serviceOf(x.serviceId)};
}
const keys="/api/admin/email/api-keys";
export async function listKeys(after?:string,serviceId?:string):Promise<KeyMetadata[]> {
  if(after&&!uuid.test(after)) throw new ApiFailure(400);
  const x=await request(keys+"?limit=50"+(after?"&after="+after:"")+ofService(serviceId),"GET");
  if(!Array.isArray(x)||x.length>50) throw new ApiFailure(0);
  return x.map(keyMetadata);
}
export async function revokeKey(id:string):Promise<void> {
  if(!uuid.test(id)) throw new ApiFailure(400);
  await request(keys+"/"+id+"/revoke","POST",{},await token());
}

export const validAdminName=(name:string)=>name.length>=1&&name.length<=80&&/^[A-Za-z0-9](?:[A-Za-z0-9 ._-]*[A-Za-z0-9])?$/.test(name);
const nonemptyId=(id:unknown):id is string=>typeof id==="string"&&uuid.test(id)&&id!=="00000000-0000-0000-0000-000000000000";
export interface SenderGroup extends Scoped { id:string; name:string; enabled:boolean; version:number; senderIds:string[] }
function senderGroup(value:unknown):SenderGroup {
  if(!value||typeof value!=="object") throw new ApiFailure(0);
  const x=value as Partial<SenderGroup>;
  if(!nonemptyId(x.id)||typeof x.name!=="string"||!validAdminName(x.name)||
    typeof x.enabled!=="boolean"||typeof x.version!=="number"||!Number.isSafeInteger(x.version)||x.version<0||
    !Array.isArray(x.senderIds)||x.senderIds.length>100||!x.senderIds.every(nonemptyId)||
    new Set(x.senderIds.map(id=>id.toLowerCase())).size!==x.senderIds.length) throw new ApiFailure(0);
  return {id:x.id,name:x.name,enabled:x.enabled,version:x.version,senderIds:[...x.senderIds],...serviceOf(x.serviceId)};
}
const groups="/api/admin/email/sender-groups";
export async function listGroups(after?:string,serviceId?:string):Promise<SenderGroup[]> {
  if(after&&!nonemptyId(after)) throw new ApiFailure(400);
  const x=await request(groups+"?limit=50"+(after?"&after="+after:"")+ofService(serviceId),"GET");
  if(!Array.isArray(x)||x.length>50) throw new ApiFailure(0);
  return x.map(senderGroup);
}
export async function createGroup(name:string,serviceId?:string):Promise<SenderGroup> {
  if(!validAdminName(name)) throw new ApiFailure(400);
  return senderGroup(await request(groups,"POST",{name,...into(serviceId)},await token()));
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

export interface IssuedKey { key:KeyMetadata; secret:string }
export const validLifetime=(value:string)=>/^[1-9][0-9]{0,2}$/.test(value)&&Number(value)<=365;
function issuedKey(value:unknown):IssuedKey {
  if(!value||typeof value!=="object") throw new ApiFailure(0);
  const x=value as Partial<IssuedKey>,key=keyMetadata(x.key);
  if(typeof x.secret!=="string"||!/^rystem_v1_[0-9a-f]{32}\.[0-9a-f]{64}$/.test(x.secret)||
    x.secret.slice(10,42)!==key.id.replace(/-/g,"").toLowerCase()||key.revokedAt!==null||key.replacedBy!==null) throw new ApiFailure(0);
  return {key,secret:x.secret};
}
export async function issueKey(name:string,lifetimeDays:number,grants:KeyGrant[]):Promise<IssuedKey> {
  if(!validAdminName(name)||!Number.isInteger(lifetimeDays)||lifetimeDays<1||lifetimeDays>365) throw new ApiFailure(400);
  const result=issuedKey(await request(keys,"POST",{name,lifetimeDays,grants:keyGrants(grants)},await token()));
  if(result.key.name!==name||result.key.grants.length!==grants.length||!grants.every(g=>result.key.grants.some(x=>x.target===g.target&&x.targetId.toLowerCase()===g.targetId.toLowerCase()))) throw new ApiFailure(0);
  return result;
}
export async function rotateKey(previous:KeyMetadata,lifetimeDays:number):Promise<IssuedKey> {
  if(!nonemptyId(previous.id)||!Number.isInteger(lifetimeDays)||lifetimeDays<1||lifetimeDays>365) throw new ApiFailure(400);
  const result=issuedKey(await request(keys+"/"+previous.id+"/rotate","POST",{lifetimeDays},await token()));
  if(result.key.id.toLowerCase()===previous.id.toLowerCase()||result.key.name!==previous.name||result.key.grants.length!==previous.grants.length||
    !previous.grants.every(g=>result.key.grants.some(x=>x.target===g.target&&x.targetId.toLowerCase()===g.targetId.toLowerCase()))) throw new ApiFailure(0);
  return result;
}

const suppressions="/api/admin/email/suppressions";
export type ReleaseReason="confirmed_error"|"confirmed_reconsent";
export interface Suppression {address:string;createdAt:string;source:"manual"|"hard_bounce"|"complaint";actorId:string|null;revision:string;canRelease:boolean}
export interface SuppressionPage {entries:Suppression[];nextAfter:string|null}
const validAddress=(x:unknown):x is string=>typeof x==="string"&&x.length>0&&x.length<=254&&!/[\s\u0000-\u001f\u007f]/.test(x)&&x.includes("@");
function suppression(value:unknown):Suppression {
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<Suppression>;
 if(!validAddress(x.address)||!validDate(x.createdAt)||(x.source!=="manual"&&x.source!=="hard_bounce"&&x.source!=="complaint")||
   !(x.actorId===null||nonemptyId(x.actorId))||!nonemptyId(x.revision)||typeof x.canRelease!=="boolean"||
   (x.source!=="manual"&&x.canRelease))throw new ApiFailure(0);
 return {address:x.address,createdAt:x.createdAt,source:x.source,actorId:x.actorId,revision:x.revision,canRelease:x.canRelease};
}
export async function listSuppressions(after:string|null=null):Promise<SuppressionPage>{
 if(after!==null&&!validAddress(after))throw new ApiFailure(400);
 const v=await request(suppressions+"/list","POST",{after,limit:50},await token());
 if(!v||typeof v!=="object")throw new ApiFailure(0);
 const x=v as Partial<SuppressionPage>;
 if(!Array.isArray(x.entries)||x.entries.length>50||!(x.nextAfter===null||validAddress(x.nextAfter)))throw new ApiFailure(0);
 const entries=x.entries.map(suppression);
 if(x.nextAfter!==null&&(entries.length!==50||entries[49].address!==x.nextAfter||x.nextAfter===after))throw new ApiFailure(0);
 return {entries,nextAfter:x.nextAfter};
}
export async function addSuppression(address:string):Promise<void>{
 if(!validAddress(address))throw new ApiFailure(400);
 await request(suppressions,"POST",{address},await token());
}
export async function releaseSuppression(entry:Suppression,reason:ReleaseReason):Promise<void>{
 if(!entry.canRelease||entry.source!=="manual"||!validAddress(entry.address)||!nonemptyId(entry.revision)||
    (reason!=="confirmed_error"&&reason!=="confirmed_reconsent"))throw new ApiFailure(400);
 await request(suppressions+"/release","POST",{address:entry.address,revision:entry.revision,reason},await token());
}
export interface BounceHold {revision:string;heldAt:string;evidenceComplete:boolean;remaining:number}
const nonnegative=(x:unknown):x is number=>typeof x==="number"&&Number.isSafeInteger(x)&&x>=0;
export async function readHold():Promise<BounceHold|null>{
 const v=await request(suppressions+"/hold","GET");
 if(!v||typeof v!=="object")throw new ApiFailure(0);
 const x=v as {held?:unknown;hold?:Partial<BounceHold>|null};
 if(x.held===false&&x.hold===null)return null;
 const hold=x.hold;
 if(x.held!==true||!hold||!nonemptyId(hold.revision)||!validDate(hold.heldAt)||
    typeof hold.evidenceComplete!=="boolean"||!nonnegative(hold.remaining))throw new ApiFailure(0);
 return {revision:hold.revision,heldAt:hold.heldAt,evidenceComplete:hold.evidenceComplete,remaining:hold.remaining};
}
export async function reconcileHold(revision:string):Promise<void>{
 if(!nonemptyId(revision))throw new ApiFailure(400);
 const v=await request(suppressions+"/hold/reconcile","POST",{revision},await token());
 if(!v||typeof v!=="object")throw new ApiFailure(0);
 const x=v as {released?:unknown;moved?:unknown;remaining?:unknown};
 if(typeof x.released!=="boolean"||!nonnegative(x.moved)||x.moved>100||!nonnegative(x.remaining)||
    (x.released&&x.remaining!==0))throw new ApiFailure(0);
}

const unsubscribes="/api/admin/email/unsubscribes";
export interface UnsubscribeKey {senderAddress:string;address:string}
export interface Unsubscription extends UnsubscribeKey {createdAt:string}
export interface UnsubscribePage {entries:Unsubscription[];nextAfter:UnsubscribeKey|null}
function unsubscribeKey(value:unknown):UnsubscribeKey {
 const x=value as Partial<UnsubscribeKey>|null;
 if(!x||!validAddress(x.senderAddress)||!validAddress(x.address))throw new ApiFailure(0);
 return {senderAddress:x.senderAddress,address:x.address};
}
export async function listUnsubscribes(after:UnsubscribeKey|null=null):Promise<UnsubscribePage>{
 const v=await request(unsubscribes+"/list","POST",{after,limit:50},await token());
 const x=v as {entries?:unknown;nextAfter?:unknown}|null;
 if(!x||!Array.isArray(x.entries)||x.entries.length>50)throw new ApiFailure(0);
 const entries=x.entries.map((entry:Partial<Unsubscription>|null)=>{
   const key=unsubscribeKey(entry);
   if(!validDate(entry!.createdAt))throw new ApiFailure(0);
   return {...key,createdAt:entry!.createdAt};
 });
 const nextAfter=x.nextAfter===null?null:unsubscribeKey(x.nextAfter);
 if(nextAfter&&entries.length!==50)throw new ApiFailure(0);
 return {entries,nextAfter};
}
export async function removeUnsubscribe(entry:UnsubscribeKey):Promise<void>{
 await request(unsubscribes+"/remove","POST",{senderAddress:entry.senderAddress,address:entry.address},await token());
}
const unsubscribeSettings="/api/admin/email/delivery/unsubscribe";
function publicAddress(value:unknown):string|null {
 const x=value as {publicBaseUrl?:unknown}|null;
 if(!x||!(x.publicBaseUrl===null||(typeof x.publicBaseUrl==="string"&&x.publicBaseUrl.startsWith("https://"))))throw new ApiFailure(0);
 return x.publicBaseUrl;
}
export async function readPublicAddress():Promise<string|null>{
 return publicAddress(await request(unsubscribeSettings,"GET"));
}
export async function savePublicAddress(address:string|null):Promise<string|null>{
 return publicAddress(await request(unsubscribeSettings,"POST",{publicBaseUrl:address},await token()));
}

const organizations="/api/admin/organizations";
export interface Organization {id:string;name:string;createdAt:string}
export interface OrganizationStatus extends Organization {active:boolean}
export const validOrganizationName=(name:string)=>name.trim().length>=1&&name.trim().length<=120&&!/[\u0000-\u001f\u007f-\u009f]/.test(name);
export const validUsername=(name:string)=>/^[A-Za-z0-9._-]{1,64}$/.test(name);
export const validTemporaryPassword=(secret:string)=>secret.length>=20&&secret.length<=128&&!!secret.trim();
export const validReplacementPassword=(secret:string)=>secret.length>=15&&secret.length<=128&&!!secret.trim();
function organization(value:unknown):Organization{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<Organization>;
 if(!nonemptyId(x.id)||typeof x.name!=="string"||!validOrganizationName(x.name)||!validDate(x.createdAt))throw new ApiFailure(0);
 return {id:x.id,name:x.name,createdAt:x.createdAt};
}
export async function listOrganizations(after?:string):Promise<OrganizationStatus[]>{
 if(after&&!nonemptyId(after))throw new ApiFailure(400);
 const v=await request(organizations+"?limit=50"+(after?"&after="+after:""),"GET");
 if(!Array.isArray(v)||v.length>50)throw new ApiFailure(0);
 const items=v.map((entry:unknown)=>{
   const item=organization(entry),active=(entry as {active?:unknown}).active;
   if(typeof active!=="boolean")throw new ApiFailure(0);
   return {...item,active};
 });
 if(new Set(items.map(x=>x.id)).size!==items.length||items.some(x=>x.id===after))throw new ApiFailure(0);
 return items;
}
export async function createOrganization(name:string,username:string,initialPassword:string):Promise<Organization>{
 if(!validOrganizationName(name)||!validUsername(username)||!validTemporaryPassword(initialPassword))throw new ApiFailure(400);
 return organization(await request(organizations,"POST",{name:name.trim(),username,initialPassword},await token()));
}
export async function setOrganizationActive(id:string,active:boolean):Promise<void>{
 if(!nonemptyId(id))throw new ApiFailure(400);
 await request(organizations+"/"+id+"/active","POST",{active},await token());
}

const currentOrganization=organizations+"/current";
const administrators=currentOrganization+"/administrators";
export async function readOrganization(tenantId:string):Promise<Organization>{
 const x=organization(await request(currentOrganization,"GET"));
 if(x.id!==tenantId)throw new ApiFailure(0);
 return x;
}
export async function renameOrganization(name:string):Promise<void>{
 if(!validOrganizationName(name))throw new ApiFailure(400);
 await request(currentOrganization+"/name","POST",{name:name.trim()},await token());
}
export interface Administrator {id:string;tenantId:string;username:string;enabled:boolean;mustChangePassword:boolean;isPlatformAdministrator:boolean;
  /** Signs in with Microsoft Entra ID. */ entra:boolean}
function administrator(value:unknown,tenantId:string):Administrator{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<Administrator>;
 if(!nonemptyId(x.id)||!nonemptyId(x.tenantId)||x.tenantId!==tenantId||typeof x.username!=="string"||!validUsername(x.username)||
   typeof x.enabled!=="boolean"||typeof x.mustChangePassword!=="boolean"||typeof x.isPlatformAdministrator!=="boolean")throw new ApiFailure(0);
 return {id:x.id,tenantId:x.tenantId,username:x.username,enabled:x.enabled,mustChangePassword:x.mustChangePassword,isPlatformAdministrator:x.isPlatformAdministrator,
   entra:x.entra===true};
}
export async function listAdministrators(tenantId:string):Promise<Administrator[]>{
 const v=await request(administrators,"GET");
 if(!Array.isArray(v)||v.length>10000)throw new ApiFailure(0);
 const items=v.map(x=>administrator(x,tenantId));
 if(new Set(items.map(x=>x.id)).size!==items.length)throw new ApiFailure(0);
 return items;
}
export async function createAdministrator(tenantId:string,username:string,initialPassword:string):Promise<Administrator>{
 if(!validUsername(username)||!validTemporaryPassword(initialPassword))throw new ApiFailure(400);
 const x=administrator(await request(administrators,"POST",{username,initialPassword},await token()),tenantId);
 if(x.username!==username||!x.enabled||!x.mustChangePassword||x.isPlatformAdministrator)throw new ApiFailure(0);
 return x;
}
export async function setAdministratorEnabled(id:string,enabled:boolean):Promise<void>{
 if(!nonemptyId(id))throw new ApiFailure(400);
 await request(administrators+"/"+id+"/enabled","POST",{enabled},await token());
}

// Without a temporary password only the second verification of an account of Microsoft is reset.
export async function resetAdministratorPassword(id:string,temporaryPassword:string|null,code?:string):Promise<void>{
 if(!nonemptyId(id)||temporaryPassword!==null&&!validTemporaryPassword(temporaryPassword))throw new ApiFailure(400);
 await request(administrators+"/"+id+"/reset","POST",{temporaryPassword,...(code?{code}:{})},await token());
}

/** Without an actor: what the service did by itself. */
export interface AuditEvent {id:string;tenantId:string;actorTenantId:string|null;actorAdministratorId:string|null;targetAdministratorId:string|null;action:string;occurredAt:string}
/** A named area of the organization with its own domains, senders, keys and usage. Never deleted. */
export interface Service {id:string;name:string;isDefault:boolean;archived:boolean;version:number;domains:number;senders:number;apiKeys:number;
  mailboxes:number}
function service(value:unknown):Service{
  const x=(value??{}) as Partial<Service>;
  const counted=(n:unknown):n is number=>typeof n==="number"&&Number.isSafeInteger(n)&&n>=0;
  if(!nonemptyId(x.id)||typeof x.name!=="string"||!x.name||x.name.length>80||typeof x.isDefault!=="boolean"||typeof x.archived!=="boolean"||
    !counted(x.version)||!counted(x.domains)||!counted(x.senders)||!counted(x.apiKeys)||!counted(x.mailboxes))throw new ApiFailure(0);
  return {id:x.id,name:x.name,isDefault:x.isDefault,archived:x.archived,version:x.version,domains:x.domains,senders:x.senders,
    apiKeys:x.apiKeys,mailboxes:x.mailboxes};
}
const services="/api/admin/organizations/current/services";
export const validServiceName=(name:string)=>{
  const trimmed=name.trim();
  return trimmed.length>=1&&trimmed.length<=80&&!/[\u0000-\u001f\u007f-\u009f\u2028\u2029\u061c\u200e\u200f\u202a-\u202e\u2066-\u2069]/.test(name);
};
export async function listServices():Promise<Service[]>{
  const v=await request(services,"GET");
  if(!Array.isArray(v)||v.length>50)throw new ApiFailure(0);
  return v.map(service);
}
export async function createService(name:string):Promise<void>{await request(services,"POST",{name:name.trim()},await token());}
const serviceChange=async(id:string,change:"rename"|"archive"|"restore",body:object)=>{
  if(!nonemptyId(id))throw new ApiFailure(400);
  await request(services+"/"+id+"/"+change,"POST",body,await token());
};
export const renameService=(id:string,name:string,version:number)=>serviceChange(id,"rename",{name:name.trim(),version});
export const archiveService=(id:string,version:number)=>serviceChange(id,"archive",{version});
export const restoreService=(id:string,version:number)=>serviceChange(id,"restore",{version});

export async function listAudit(tenantId:string,limit:50|100=50):Promise<AuditEvent[]>{
 if(!nonemptyId(tenantId)||(limit!==50&&limit!==100))throw new ApiFailure(400);
 const v=await request(currentOrganization+"/audit?limit="+limit,"GET");
 if(!Array.isArray(v)||v.length>limit)throw new ApiFailure(0);
 const items=v.map((entry:unknown):AuditEvent=>{
   if(!entry||typeof entry!=="object")throw new ApiFailure(0);
   const x=entry as Partial<AuditEvent>;
   if(!nonemptyId(x.id)||x.tenantId!==tenantId||
     !(x.actorTenantId===null&&x.actorAdministratorId===null||nonemptyId(x.actorTenantId)&&nonemptyId(x.actorAdministratorId))||
     !(x.targetAdministratorId===null||nonemptyId(x.targetAdministratorId))||typeof x.action!=="string"||
     !/^[a-z][a-z0-9_.-]{0,99}$/.test(x.action)||!validDate(x.occurredAt))throw new ApiFailure(0);
   return {id:x.id,tenantId,actorTenantId:x.actorTenantId??null,actorAdministratorId:x.actorAdministratorId??null,targetAdministratorId:x.targetAdministratorId,action:x.action,occurredAt:x.occurredAt};
 });
 if(new Set(items.map(x=>x.id)).size!==items.length)throw new ApiFailure(0);
 return items;
}

type PublicationStatus="present"|"missing"|"multiple"|"unavailable"|"malformed";
export interface PublicationDiagnostics {domainId:string;scope:"exact-owner-publication-only";spf:{status:PublicationStatus};dmarc:{status:PublicationStatus;policy:"none"|"quarantine"|"reject"|null;dkimAlignment:"r"|"s"|null;spfAlignment:"r"|"s"|null;testMode:"y"|"n"|null}}
const oneOf=<T extends string>(x:unknown,values:readonly T[]):x is T=>typeof x==="string"&&values.includes(x as T);
export async function diagnoseDomain(id:string):Promise<PublicationDiagnostics>{
 if(!nonemptyId(id))throw new ApiFailure(400);
 const v=await request(domains+"/"+id+"/diagnostics","POST",{},await token());
 if(!v||typeof v!=="object")throw new ApiFailure(0);
 const x=v as Partial<PublicationDiagnostics>,s=x.spf,d=x.dmarc;
 if(x.domainId!==id||x.scope!=="exact-owner-publication-only"||!s||!d||
   !oneOf(s.status,["present","missing","multiple","unavailable"] as const)||
   !oneOf(d.status,["present","missing","multiple","unavailable","malformed"] as const)||
   !(d.policy===null||oneOf(d.policy,["none","quarantine","reject"] as const))||
   !(d.dkimAlignment===null||oneOf(d.dkimAlignment,["r","s"] as const))||
   !(d.spfAlignment===null||oneOf(d.spfAlignment,["r","s"] as const))||
   !(d.testMode===null||oneOf(d.testMode,["y","n"] as const)))throw new ApiFailure(0);
 if(d.status!=="present"&&[d.policy,d.dkimAlignment,d.spfAlignment,d.testMode].some(v=>v!==null))throw new ApiFailure(0);
 return {domainId:id,scope:x.scope,spf:{status:s.status},dmarc:{status:d.status,policy:d.policy,dkimAlignment:d.dkimAlignment,spfAlignment:d.spfAlignment,testMode:d.testMode}};
}

export type DkimStatus="pending"|"active"|"retiring"|"revoked";
export interface DkimKey {id:string;domainId:string;selector:string;txtName:string;txtValue:string;txtSegments:string[];createdAt:string;status:DkimStatus;publicationVerified:boolean;publicationVerifiedUntil:string|null}
function dkimPath(domain:Domain):string{
 if(!nonemptyId(domain.id))throw new ApiFailure(400);
 return domains+"/"+domain.id+"/dkim";
}
function dkimKey(value:unknown,domain:Domain):DkimKey{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<DkimKey>&{publicKey?:unknown};
 if(!nonemptyId(x.id)||x.domainId!==domain.id||x.selector!=="s"+x.id.replace(/-/g,"").toLowerCase()||
   x.txtName!==x.selector+"._domainkey."+domain.name||x.txtName.length>253||
   typeof x.publicKey!=="string"||x.publicKey.length<1||x.publicKey.length>2048||!/^[A-Za-z0-9+/]+={0,2}$/.test(x.publicKey)||
   x.txtValue!=="v=DKIM1; k=rsa; h=sha256; p="+x.publicKey||
   !Array.isArray(x.txtSegments)||x.txtSegments.length<1||x.txtSegments.length>9||
   !x.txtSegments.every(s=>typeof s==="string"&&s.length>=1&&s.length<=255)||x.txtSegments.join("")!==x.txtValue||
   !validDate(x.createdAt)||!oneOf(x.status,["pending","active","retiring","revoked"] as const)||
   typeof x.publicationVerified!=="boolean"||!(x.publicationVerifiedUntil===null||validDate(x.publicationVerifiedUntil))||
   x.publicationVerified!==(x.publicationVerifiedUntil!==null))throw new ApiFailure(0);
 return {id:x.id,domainId:domain.id,selector:x.selector,txtName:x.txtName,txtValue:x.txtValue,txtSegments:[...x.txtSegments],createdAt:x.createdAt,status:x.status,publicationVerified:x.publicationVerified,publicationVerifiedUntil:x.publicationVerifiedUntil};
}
export async function listDkimKeys(domain:Domain):Promise<DkimKey[]>{
 const v=await request(dkimPath(domain),"GET");
 if(!Array.isArray(v)||v.length>4)throw new ApiFailure(0);
 const keys=v.map(x=>dkimKey(x,domain));
 if(new Set(keys.map(x=>x.id)).size!==keys.length||keys.filter(x=>x.status==="active").length>1)throw new ApiFailure(0);
 return keys;
}
export async function createDkimKey(domain:Domain):Promise<DkimKey>{
 const path=dkimPath(domain),x=dkimKey(await request(path,"POST",{},await token()),domain);
 if(x.status!=="pending")throw new ApiFailure(0);
 return x;
}
function dkimKeyPath(domain:Domain,key:DkimKey):string{
 if(!nonemptyId(key.id)||key.domainId!==domain.id)throw new ApiFailure(400);
 return dkimPath(domain)+"/"+key.id;
}
export async function verifyDkimKey(domain:Domain,key:DkimKey):Promise<DkimKey>{
 const path=dkimKeyPath(domain,key),x=dkimKey(await request(path+"/verify","POST",{},await token()),domain);
 if(x.id!==key.id||!x.publicationVerified)throw new ApiFailure(0);
 return x;
}
export async function activateDkimKey(domain:Domain,key:DkimKey,expectedActiveKeyId:string|null):Promise<void>{
 if(key.status!=="pending"||!key.publicationVerified||!key.publicationVerifiedUntil||Date.parse(key.publicationVerifiedUntil)<=Date.now()||
   !(expectedActiveKeyId===null||nonemptyId(expectedActiveKeyId))||expectedActiveKeyId===key.id)throw new ApiFailure(400);
 await request(dkimKeyPath(domain,key)+"/activate","POST",{expectedActiveKeyId},await token());
}
export async function revokeDkimKey(domain:Domain,key:DkimKey):Promise<void>{
 if(key.status==="revoked")throw new ApiFailure(400);
 await request(dkimKeyPath(domain,key)+"/revoke","POST",{},await token());
}

// The codes, states and reasons of SendReadinessService.cs.
export const readinessCodes=["domain_verified","dns_proof","dkim_active","sender_enabled","api_key","transport","queue","retention","public_api","test_message"] as const;
const readinessReasons=["no_domain","not_verified","waiting","expired","expiring","refresh_disabled","disabled","no_key","no_sender",
  "full","bounce_hold","delayed","overdue","no_url","none_recent","no_transport","transport_not_allowed"] as const;
export type ReadinessCode=typeof readinessCodes[number];
export interface ReadinessCheck {code:ReadinessCode;state:"ok"|"attention"|"blocked";reason:typeof readinessReasons[number]|null;until:string|null}
export interface Readiness {state:"ready"|"attention"|"blocked";publicApiBaseUrl:string|null;exampleSenderId:string|null;exampleFrom:string|null;checks:ReadinessCheck[]}
function readinessCheck(value:unknown):ReadinessCheck{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<ReadinessCheck>;
 if(!oneOf(x.code,readinessCodes)||!oneOf(x.state,["ok","attention","blocked"] as const)||
   !(x.reason===null||oneOf(x.reason,readinessReasons))||(x.reason===null)!==(x.state==="ok")||
   !(x.until===null||validDate(x.until)))throw new ApiFailure(0);
 return {code:x.code,state:x.state,reason:x.reason,until:x.until};
}
let pendingReadiness:Promise<Readiness>|null=null;
/** Several screens ask: while one answer is on its way they share it, and nothing is kept afterwards. */
export function readReadiness():Promise<Readiness>{
 if(pendingReadiness)return pendingReadiness;
 const read=fetchReadiness().finally(()=>{if(pendingReadiness===read)pendingReadiness=null;});
 return pendingReadiness=read;
}
async function fetchReadiness():Promise<Readiness>{
 const v=await request("/api/admin/email/readiness","GET");
 if(!v||typeof v!=="object")throw new ApiFailure(0);
 const x=v as Partial<Readiness>;
 if(!oneOf(x.state,["ready","attention","blocked"] as const)||
   !(x.publicApiBaseUrl===null||typeof x.publicApiBaseUrl==="string"&&x.publicApiBaseUrl.length<=2048&&/^https:\/\/\S+$/.test(x.publicApiBaseUrl))||
   !(x.exampleSenderId===null&&x.exampleFrom===null||nonemptyId(x.exampleSenderId)&&validAddress(x.exampleFrom))||
   !Array.isArray(x.checks)||x.checks.length!==readinessCodes.length)throw new ApiFailure(0);
 const checks=x.checks.map(readinessCheck);
 if(new Set(checks.map(c=>c.code)).size!==checks.length)throw new ApiFailure(0);
 return {state:x.state,publicApiBaseUrl:x.publicApiBaseUrl,exampleSenderId:x.exampleSenderId,exampleFrom:x.exampleFrom,checks};
}

export const transportKinds=["platform_relay","tenant_relay","direct"] as const;
export type TransportKind=typeof transportKinds[number];
export type TlsMode="starttls"|"implicit";
export interface Relay {host:string;port:number;tls:TlsMode;username:string;passwordSet:boolean}
/** A missing password keeps the saved one. */
export interface RelayInput {host:string;port:number;tls:TlsMode;username:string;password?:string}
export type DeliveryStatus="selected"|"not_configured"|"not_allowed"|"unavailable";
export interface Transport {selected:TransportKind|null;status:DeliveryStatus;allowed:TransportKind[];relay:Relay|null;
  returnPathMode:"sender"|"aligned";retryWindowHours:number;revision:number}
export const relayTestResults=["ok","not_configured","dns_failed","address_not_allowed","connect_failed","tls_failed",
  "authentication_failed","timeout","failed"] as const;
export type RelayTestResult=typeof relayTestResults[number];
export interface DeliveryPolicy {organizationId:string;allowed:TransportKind[];selected:TransportKind|null;revision:number;directPaused:boolean}
export type ReturnPathMode="sender"|"aligned";
export interface PlatformRelay {relay:Relay|null;returnPathMode:ReturnPathMode;revision:number;source:"portal"|"deployment"}

function record(value:unknown):Record<string,unknown>{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 return value as Record<string,unknown>;
}
const kind=(x:unknown):x is TransportKind=>transportKinds.includes(x as TransportKind);
function kinds(value:unknown):TransportKind[]{
 if(!Array.isArray(value)||value.length>transportKinds.length||!value.every(kind)||new Set(value).size!==value.length)throw new ApiFailure(0);
 return value;
}
function relay(value:unknown):Relay|null{
 if(value===null)return null;
 const x=record(value);
 // A password in an answer would be a server fault: nothing of it is kept or shown.
 if(typeof x.host!=="string"||!x.host||x.host.length>253||!nonnegative(x.port)||x.port<1||x.port>65535||
   (x.tls!=="starttls"&&x.tls!=="implicit")||typeof x.username!=="string"||x.username.length>256||
   typeof x.passwordSet!=="boolean"||"password" in x)throw new ApiFailure(0);
 return {host:x.host,port:x.port,tls:x.tls,username:x.username,passwordSet:x.passwordSet};
}
function returnPath(value:unknown):"sender"|"aligned"{
 if(value!=="sender"&&value!=="aligned")throw new ApiFailure(0);
 return value;
}
function transport(value:unknown):Transport{
 const x=record(value);
 if(!(x.selected===null||kind(x.selected))||!["selected","not_configured","not_allowed","unavailable"].includes(x.status as string)||
   !nonnegative(x.retryWindowHours)||x.retryWindowHours<1||x.retryWindowHours>120||!nonnegative(x.revision))throw new ApiFailure(0);
 return {selected:x.selected,status:x.status as DeliveryStatus,allowed:kinds(x.allowed),relay:relay(x.relay),
   returnPathMode:returnPath(x.returnPathMode),retryWindowHours:x.retryWindowHours,revision:x.revision};
}
function testResult(value:unknown):RelayTestResult{
 const result=relayTestResults.find(x=>x===record(value).result);
 if(!result)throw new ApiFailure(0);
 return result;
}
const transportPath="/api/admin/email/transport";
export async function readTransport():Promise<Transport>{
 return transport(await request(transportPath,"GET"));
}
export async function saveTransport(input:{selected:TransportKind;relay:RelayInput|null;retryWindowHours:number;
  returnPathMode:"sender"|"aligned";expectedRevision:number}):Promise<Transport>{
 return transport(await request(transportPath,"POST",input,await token()));
}
export async function testTransport():Promise<RelayTestResult>{
 return testResult(await request(transportPath+"/test","POST",{},await token()));
}

const delivery="/api/admin/email/delivery";
function deliveryPolicy(value:unknown,organizationId:string):DeliveryPolicy{
 const x=record(value);
 if(x.organizationId!==organizationId||!(x.selected===null||kind(x.selected))||!nonnegative(x.revision)||
   !["boolean","undefined"].includes(typeof x.directPaused))throw new ApiFailure(0);
 return {organizationId,allowed:kinds(x.allowed),selected:x.selected,revision:x.revision,directPaused:x.directPaused===true};
}
export async function readDeliveryPolicy(organizationId:string):Promise<DeliveryPolicy>{
 if(!nonemptyId(organizationId))throw new ApiFailure(400);
 return deliveryPolicy(await request(delivery+"/organizations/"+organizationId,"GET"),organizationId);
}
export async function saveDeliveryPolicy(organizationId:string,allowed:TransportKind[],expectedRevision:number):Promise<DeliveryPolicy>{
 if(!nonemptyId(organizationId))throw new ApiFailure(400);
 return deliveryPolicy(await request(delivery+"/organizations/"+organizationId,"POST",{allowed,expectedRevision},await token()),organizationId);
}
function platformRelay(value:unknown):PlatformRelay{
 const x=record(value);
 if(!nonnegative(x.revision)||(x.source!=="portal"&&x.source!=="deployment"))throw new ApiFailure(0);
 return {relay:relay(x.relay),returnPathMode:returnPath(x.returnPathMode),revision:x.revision,source:x.source};
}
export async function readPlatformRelay():Promise<PlatformRelay>{
 return platformRelay(await request(delivery+"/platform-relay","GET"));
}
export async function savePlatformRelay(input:RelayInput,returnPathMode:"sender"|"aligned",expectedRevision:number):Promise<PlatformRelay>{
 return platformRelay(await request(delivery+"/platform-relay","POST",{...input,returnPathMode,expectedRevision},await token()));
}
export async function testPlatformRelay():Promise<RelayTestResult>{
 return testResult(await request(delivery+"/platform-relay/test","POST",{},await token()));
}

// The answer of DnsProvisioningEndpoints.cs.
export type DnsPurpose="ownership"|"dkim"|"spf"|"dmarc"|"return_path"|"inbound"|"client_discovery";
export type DnsStatus="published"|"missing"|"different"|"conflict"|"unavailable"|"not_configured";
const dnsReasons=["not_found","value_mismatch","multiple_records","cname_conflict","name_doubled","quoted_value","dns_unavailable",
  "not_configured","spf_include_missing","spf_invalid","spf_redirect","spf_too_many_lookups","spf_allows_all","dmarc_invalid"] as const;
export type DnsReason=typeof dnsReasons[number];
export interface DnsCheck {status:DnsStatus;reason:DnsReason|null;observed:string[];suggestedValue:string|null}
export interface DnsRecord {id:string;purpose:DnsPurpose;name:string;relativeName:string;type:"TXT"|"MX"|"SRV";value:string|null;ttl:number;
  requirement:"required"|"recommended";key:{id:string;status:"pending"|"active"|"retiring";publicationVerified:boolean}|null;check:DnsCheck|null}
export type DnsDriftState="missing"|"changed"|"not_published";
/** What the scheduled comparison found about records the portal published. */
export interface DnsDrift {checkedAt:string|null;failure:DnsProviderCheck|null;
  records:{name:string;type:string;state:DnsDriftState;observed:string[];checkedAt:string}[]}
export interface DnsView {domainId:string;domain:string;zone:string;claimed:boolean;verified:boolean;enabled:boolean;policyAllowed:boolean;
  transport:TransportKind|null;spfInclude:{value:string|null;source:"platform"|"organization"|null;editable:boolean};
  dkim:"disabled"|"none"|"present";records:DnsRecord[];checkedAt:string|null;drift:DnsDrift|null}
const text=(x:unknown,maximum:number):x is string=>typeof x==="string"&&x.length>0&&x.length<=maximum;
function dnsCheck(value:unknown):DnsCheck|null{
 if(value===null)return null;
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<DnsCheck>;
 if(!oneOf(x.status,["published","missing","different","conflict","unavailable","not_configured"] as const)||
   !(x.reason===null||oneOf(x.reason,dnsReasons))||!Array.isArray(x.observed)||x.observed.length>5||
   !x.observed.every(v=>typeof v==="string"&&v.length<=1000)||
   !(x.suggestedValue===null||text(x.suggestedValue,4096)))throw new ApiFailure(0);
 return {status:x.status,reason:x.reason,observed:[...x.observed],suggestedValue:x.suggestedValue};
}
function dnsRecord(value:unknown,domainName:string):DnsRecord{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<DnsRecord>,key=x.key;
 // Only names of this domain are ever shown as records to create.
 if(!text(x.id,64)||!oneOf(x.purpose,["ownership","dkim","spf","dmarc","return_path","inbound","client_discovery"] as const)||!text(x.name,253)||
   !(x.name===domainName||x.name.endsWith("."+domainName))||!text(x.relativeName,253)||x.type!==(x.purpose==="return_path"||x.purpose==="inbound"?"MX":x.purpose==="client_discovery"?"SRV":"TXT")||
   !(x.value===null||text(x.value,4096))||typeof x.ttl!=="number"||!Number.isSafeInteger(x.ttl)||x.ttl<1||
   !oneOf(x.requirement,["required","recommended"] as const)||
   !(key===null||!!key&&nonemptyId(key.id)&&oneOf(key.status,["pending","active","retiring"] as const)&&typeof key.publicationVerified==="boolean"))
   throw new ApiFailure(0);
 return {id:x.id,purpose:x.purpose,name:x.name,relativeName:x.relativeName,type:x.type as DnsRecord["type"],value:x.value,ttl:x.ttl,requirement:x.requirement,
   key:key?{id:key.id,status:key.status,publicationVerified:key.publicationVerified}:null,check:dnsCheck(x.check)};
}
const providerChecks=["success","unauthorized","zone_not_found","conflict","rate_limited","unavailable","uncertain"] as const;
function dnsDrift(value:unknown,domainName:string):DnsDrift|null{
 if(value===null)return null;
 const x=value as Partial<DnsDrift>|undefined;
 if(!x||!(x.checkedAt===null||validDate(x.checkedAt))||!(x.failure===null||oneOf(x.failure,providerChecks))||
   !Array.isArray(x.records)||x.records.length>50)throw new ApiFailure(0);
 return {checkedAt:x.checkedAt,failure:x.failure,records:x.records.map(r=>{
   if(!r||!text(r.name,253)||!(r.name===domainName||r.name.endsWith("."+domainName))||!text(r.type,8)||
     !oneOf(r.state,["missing","changed","not_published"] as const)||!Array.isArray(r.observed)||r.observed.length>5||
     !r.observed.every(v=>typeof v==="string"&&v.length<=1000)||!validDate(r.checkedAt))throw new ApiFailure(0);
   return {name:r.name,type:r.type,state:r.state,observed:[...r.observed],checkedAt:r.checkedAt};
 })};
}
function dnsView(value:unknown,id:string):DnsView{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<DnsView>,include=x.spfInclude;
 if(x.domainId!==id||!text(x.domain,253)||!text(x.zone,253)||typeof x.claimed!=="boolean"||typeof x.verified!=="boolean"||
   typeof x.enabled!=="boolean"||typeof x.policyAllowed!=="boolean"||
   !(x.transport===null||oneOf(x.transport,["platform_relay","tenant_relay","direct"] as const))||
   !include||!(include.value===null||text(include.value,253))||
   !(include.source===null||oneOf(include.source,["platform","organization"] as const))||typeof include.editable!=="boolean"||
   !oneOf(x.dkim,["disabled","none","present"] as const)||!Array.isArray(x.records)||x.records.length<1||x.records.length>20||
   !(x.checkedAt===null||validDate(x.checkedAt)))throw new ApiFailure(0);
 const domainName=x.domain,records=x.records.map(r=>dnsRecord(r,domainName));
 if(new Set(records.map(r=>r.id)).size!==records.length)throw new ApiFailure(0);
 return {domainId:id,domain:domainName,zone:x.zone,claimed:x.claimed,verified:x.verified,enabled:x.enabled,policyAllowed:x.policyAllowed,
   transport:x.transport,spfInclude:{value:include.value,source:include.source,editable:include.editable},dkim:x.dkim,records,checkedAt:x.checkedAt,
   drift:dnsDrift(x.drift,domainName)};
}
function dnsPath(id:string):string{
 if(!nonemptyId(id))throw new ApiFailure(400);
 return domains+"/"+id+"/dns";
}
export async function readDnsRecords(id:string):Promise<DnsView>{
 return dnsView(await request(dnsPath(id),"GET"),id);
}
/** Asks DNS; spends the organization's DNS budget and records no proof. */
export async function checkDnsRecords(id:string):Promise<DnsView>{
 const path=dnsPath(id);
 return dnsView(await request(path+"/verify","POST",{},await token()),id);
}
export async function saveSpfInclude(id:string,spfInclude:string|null):Promise<DnsView>{
 const path=dnsPath(id);
 if(spfInclude!==null&&spfInclude.length>300)throw new ApiFailure(400);
 return dnsView(await request(path+"/settings","POST",{spfInclude},await token()),id);
}

export const dnsConsentVersion="dns-consent-v2";
export type DnsProvider="azure_dns"|"cloudflare"|"route53"|"google_cloud_dns";
export type DnsCredentialKind="managed_identity"|"service_principal"|"api_token"|"access_key"|"service_account";
export type DnsConnectionState="active"|"check_failed"|"revoked";
export type DnsProviderCheck="success"|"unauthorized"|"zone_not_found"|"conflict"|"rate_limited"|"unavailable"|"uncertain";
export const dnsWritableTypes=["TXT","MX","SRV"] as const;
export type DnsWritableType=typeof dnsWritableTypes[number];
export interface DnsConnection {id:string;provider:DnsProvider;credential:DnsCredentialKind;zoneResourceId:string;zoneName:string;
  recordTypes:DnsWritableType[];status:DnsConnectionState;lastCheck:DnsProviderCheck|null;checkedAt:string|null;createdAt:string;revokedAt:string|null}
/** `providers` lists those a new connection can be made to; `enabled` says whether any integration is on. */
export interface DnsConnections {enabled:boolean;providers:DnsProvider[];managedIdentity:boolean;servicePrincipal:boolean;simulated:boolean;
  consentVersion:string;connections:DnsConnection[]}
/** What an administrator types to sign in: sent once, never read back. */
export interface DnsSecrets {clientSecret?:string;apiToken?:string;accessKeyId?:string;secretAccessKey?:string;serviceAccountKey?:string}
export interface NewDnsConnection extends DnsSecrets {provider:DnsProvider;credential:DnsCredentialKind;zoneResourceId:string;
  recordTypes:DnsWritableType[];directoryId?:string;applicationId?:string}
const dnsCredentials:Record<DnsProvider,readonly DnsCredentialKind[]>={azure_dns:["managed_identity","service_principal"],
  cloudflare:["api_token"],route53:["access_key"],google_cloud_dns:["service_account"]};
function dnsConnection(value:unknown):DnsConnection{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<DnsConnection>;
 if(!nonemptyId(x.id)||!oneOf(x.provider,Object.keys(dnsCredentials) as DnsProvider[])||!oneOf(x.credential,dnsCredentials[x.provider])||
   !text(x.zoneResourceId,500)||!text(x.zoneName,253)||!Array.isArray(x.recordTypes)||x.recordTypes.length<1||x.recordTypes.length>dnsWritableTypes.length||
   !x.recordTypes.every(type=>oneOf(type,dnsWritableTypes))||!oneOf(x.status,["active","check_failed","revoked"] as const)||
   !(x.lastCheck===null||oneOf(x.lastCheck,providerChecks))||
   !(x.checkedAt===null||validDate(x.checkedAt))||!validDate(x.createdAt)||!(x.revokedAt===null||validDate(x.revokedAt)))throw new ApiFailure(0);
 return {id:x.id,provider:x.provider,credential:x.credential,zoneResourceId:x.zoneResourceId,zoneName:x.zoneName,recordTypes:x.recordTypes,
   status:x.status,lastCheck:x.lastCheck,checkedAt:x.checkedAt,createdAt:x.createdAt,revokedAt:x.revokedAt};
}
const dnsConnections="/api/admin/email/dns/connections";
export async function listDnsConnections():Promise<DnsConnections>{
 const v=await request(dnsConnections,"GET");
 if(!v||typeof v!=="object")throw new ApiFailure(0);
 const x=v as {azureDns?:{enabled?:unknown;managedIdentity?:unknown;servicePrincipal?:unknown};
   providers?:{cloudflare?:unknown;route53?:unknown;googleCloudDns?:unknown};simulated?:unknown;consentVersion?:unknown;connections?:unknown};
 const azure=x.azureDns,other=x.providers;
 if(!azure||typeof azure.enabled!=="boolean"||typeof azure.managedIdentity!=="boolean"||typeof azure.servicePrincipal!=="boolean"||
   !other||typeof other.cloudflare!=="boolean"||typeof other.route53!=="boolean"||typeof other.googleCloudDns!=="boolean"||
   typeof x.simulated!=="boolean"||!text(x.consentVersion,64)||!Array.isArray(x.connections)||x.connections.length>100)throw new ApiFailure(0);
 const providers:DnsProvider[]=[...(azure.enabled?["azure_dns" as const]:[]),...(other.cloudflare?["cloudflare" as const]:[]),
   ...(other.route53?["route53" as const]:[]),...(other.googleCloudDns?["google_cloud_dns" as const]:[])];
 return {enabled:providers.length>0,providers,managedIdentity:azure.managedIdentity,servicePrincipal:azure.servicePrincipal,simulated:x.simulated,
   consentVersion:x.consentVersion,connections:x.connections.map(dnsConnection)};
}
/** Only after the administrator accepted the consent text shown for this version. */
export async function createDnsConnection(input:NewDnsConnection):Promise<DnsConnection>{
 return dnsConnection(await request(dnsConnections,"POST",
   {provider:input.provider,credential:input.credential,zoneResourceId:input.zoneResourceId,recordTypes:input.recordTypes,
     consentVersion:dnsConsentVersion,accepted:true,directoryId:input.directoryId,applicationId:input.applicationId,
     clientSecret:input.clientSecret,apiToken:input.apiToken,accessKeyId:input.accessKeyId,secretAccessKey:input.secretAccessKey,
     serviceAccountKey:input.serviceAccountKey},await token()));
}
async function dnsConnectionAction(id:string,path:string,body:object):Promise<unknown>{
 if(!nonemptyId(id))throw new ApiFailure(400);
 return request(dnsConnections+"/"+id+path,"POST",body,await token());
}
export async function checkDnsConnection(id:string):Promise<DnsConnection>{
 return dnsConnection(await dnsConnectionAction(id,"/check",{}));
}
export async function replaceDnsSecret(id:string,secrets:DnsSecrets):Promise<DnsConnection>{
 return dnsConnection(await dnsConnectionAction(id,"/credential",secrets));
}
export async function revokeDnsConnection(id:string):Promise<void>{
 await dnsConnectionAction(id,"/revoke",{});
}

export interface DnsZoneGrant {id:string;organizationId:string;organizationName:string;zoneResourceId:string;zoneName:string;createdAt:string;revokedAt:string|null}
export interface DnsZoneGrants {managedIdentity:boolean;simulated:boolean;grants:DnsZoneGrant[]}
function zoneGrant(value:unknown):DnsZoneGrant{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<DnsZoneGrant>;
 if(!nonemptyId(x.id)||!nonemptyId(x.organizationId)||!text(x.organizationName,200)||!text(x.zoneResourceId,500)||!text(x.zoneName,253)||
   !validDate(x.createdAt)||!(x.revokedAt===null||validDate(x.revokedAt)))throw new ApiFailure(0);
 return {id:x.id,organizationId:x.organizationId,organizationName:x.organizationName,zoneResourceId:x.zoneResourceId,zoneName:x.zoneName,
   createdAt:x.createdAt,revokedAt:x.revokedAt};
}
const zoneGrants="/api/admin/platform/dns/zone-grants";
export async function listZoneGrants():Promise<DnsZoneGrants>{
 const v=await request(zoneGrants,"GET") as {managedIdentity?:unknown;simulated?:unknown;grants?:unknown}|null;
 if(!v||typeof v.managedIdentity!=="boolean"||typeof v.simulated!=="boolean"||!Array.isArray(v.grants)||v.grants.length>500)throw new ApiFailure(0);
 return {managedIdentity:v.managedIdentity,simulated:v.simulated,grants:v.grants.map(zoneGrant)};
}
export async function createZoneGrant(organizationId:string,zoneResourceId:string):Promise<void>{
 if(!nonemptyId(organizationId))throw new ApiFailure(400);
 zoneGrant(await request(zoneGrants,"POST",{organizationId,zoneResourceId},await token()));
}
export async function revokeZoneGrant(id:string):Promise<void>{
 if(!nonemptyId(id))throw new ApiFailure(400);
 await request(zoneGrants+"/"+id+"/revoke","POST",{},await token());
}

export type DnsChangeKind="create"|"add_value"|"satisfied"|"replace"|"remove"|"manual"|"blocked";
export type DnsPlanBlock="name_servers_mismatch"|"name_servers_unverified"|"delegated";
export type DnsOperationState="pending"|"applying"|"applied"|"partially_applied"|"conflict"|"failed"|"uncertain"|"cancelled";
export type DnsChangeState="applied"|"conflict"|"failed"|"uncertain"|"cancelled";
export interface DnsChange {id:string;purpose:DnsPurpose;name:string;type:string;kind:DnsChangeKind;add:string[];remove:string[];current:string[];
  requiresApproval:boolean;reason:string|null}
export interface DnsPlan {id:string;expiresAt:string;blocked:DnsPlanBlock|null;changes:DnsChange[]}
export interface DnsChangeResult {changeId:string;name:string;type:string;state:DnsChangeState;added:string[];removed:string[]}
/** rollbackOf names the operation this one undid. */
export interface DnsOperation {id:string;state:DnsOperationState;results:DnsChangeResult[];createdAt:string;rollbackOf:string|null}
const values=(x:unknown):x is string[]=>Array.isArray(x)&&x.length<=50&&x.every(item=>typeof item==="string"&&item.length<=4096);
function dnsChange(value:unknown):DnsChange{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<DnsChange>;
 if(!nonemptyId(x.id)||!oneOf(x.purpose,["ownership","dkim","spf","dmarc","return_path","inbound","client_discovery"] as const)||!text(x.name,253)||!text(x.type,8)||
   !oneOf(x.kind,["create","add_value","satisfied","replace","remove","manual","blocked"] as const)||
   !values(x.add)||!values(x.remove)||!values(x.current)||typeof x.requiresApproval!=="boolean"||
   !(x.reason===null||text(x.reason,64)))throw new ApiFailure(0);
 return {id:x.id,purpose:x.purpose,name:x.name,type:x.type,kind:x.kind,add:x.add,remove:x.remove,current:x.current,requiresApproval:x.requiresApproval,
   reason:x.reason};
}
function dnsOperation(value:unknown):DnsOperation{
 if(!value||typeof value!=="object")throw new ApiFailure(0);
 const x=value as Partial<DnsOperation>;
 if(!nonemptyId(x.id)||!oneOf(x.state,["pending","applying","applied","partially_applied","conflict","failed","uncertain","cancelled"] as const)||
   !Array.isArray(x.results)||x.results.length>100||!validDate(x.createdAt)||!(x.rollbackOf===null||nonemptyId(x.rollbackOf)))throw new ApiFailure(0);
 return {id:x.id,state:x.state,createdAt:x.createdAt,rollbackOf:x.rollbackOf,results:x.results.map((entry:unknown):DnsChangeResult=>{
   const r=entry as Partial<DnsChangeResult>;
   if(!r||!nonemptyId(r.changeId)||!text(r.name,253)||!text(r.type,8)||!oneOf(r.state,["applied","conflict","failed","uncertain","cancelled"] as const)||
     !values(r.added)||!values(r.removed))throw new ApiFailure(0);
   return {changeId:r.changeId,name:r.name,type:r.type,state:r.state,added:r.added,removed:r.removed};
 })};
}
function dnsPlan(value:unknown):DnsPlan{
 const v=value as Partial<DnsPlan>|null;
 if(!v||!nonemptyId(v.id)||!validDate(v.expiresAt)||!(v.blocked===null||oneOf(v.blocked,["name_servers_mismatch","name_servers_unverified","delegated"] as const))||
   !Array.isArray(v.changes)||v.changes.length>100)throw new ApiFailure(0);
 return {id:v.id,expiresAt:v.expiresAt,blocked:v.blocked,changes:v.changes.map(dnsChange)};
}
/** A preview; nothing is written until it is applied. */
export async function previewDnsChanges(domainId:string,connectionId:string):Promise<DnsPlan>{
 if(!nonemptyId(connectionId))throw new ApiFailure(400);
 return dnsPlan(await request(dnsPath(domainId)+"/plans","POST",{connectionId},await token()));
}
/** A preview of undoing an operation; it is applied like any other preview. */
export async function previewDnsRollback(domainId:string,operationId:string):Promise<DnsPlan>{
 if(!nonemptyId(operationId))throw new ApiFailure(400);
 return dnsPlan(await request(dnsPath(domainId)+"/operations/"+operationId+"/rollback","POST",{},await token()));
}
export async function listDnsOperations(domainId:string):Promise<DnsOperation[]>{
 const v=await request(dnsPath(domainId)+"/operations","GET");
 if(!Array.isArray(v)||v.length>20)throw new ApiFailure(0);
 return v.map(dnsOperation);
}
export async function applyDnsPlan(domainId:string,planId:string,approvedChangeIds:string[]):Promise<DnsOperation>{
 if(!nonemptyId(planId)||!approvedChangeIds.every(nonemptyId))throw new ApiFailure(400);
 return dnsOperation(await request(dnsPath(domainId)+"/plans/"+planId+"/apply","POST",{approvedChangeIds},await token()));
}
export async function readDnsOperation(domainId:string,operationId:string):Promise<DnsOperation>{
 if(!nonemptyId(operationId))throw new ApiFailure(400);
 return dnsOperation(await request(dnsPath(domainId)+"/operations/"+operationId,"GET"));
}

// Messages of the organization (MessageAdminEndpoints.cs). Never a body.
export const messageStates=["pending","sending","accepted_by_transport","failed","uncertain"] as const;
export type MessageState=typeof messageStates[number];
export const recipientStates=["pending","deferred","accepted","rejected","expired","failed","uncertain"] as const;
export type RecipientState=typeof recipientStates[number];
const unitStates=["pending","leased","handing_off","accepted","rejected","uncertain","expired","failed"] as const;
export interface MessageRecipient {address:string|null;kind:"to"|"cc"|"bcc";state:RecipientState;replyCode:number|null;
  enhancedStatus:string|null;bounce:"bounced"|"delayed"|null}
/** How a unit delivered directly was encrypted. */
export const encryptions=["none","unverified","verified"] as const;
export type Encryption=typeof encryptions[number];
export interface MessageDelivery {transport:TransportKind;state:typeof unitStates[number];attempts:number;nextAttemptAt:string|null;
  expiresAt:string;reason:string|null;tls:Encryption|null}
export interface Message extends Scoped {id:string;createdAt:string;origin:"api_key"|"portal_test"|"mailbox";state:MessageState;failure:string|null;
  from:string;subject:string|null;retained:boolean;recipients:MessageRecipient[];deliveries:MessageDelivery[];
  /** Only in the detail of one message, oldest first. */
  events:MessageEvent[]}
export const eventTypes=["email.accepted","email.relayed","email.delivered","email.deferred","email.bounced","email.failed",
  "email.uncertain","email.complained"] as const;
export const eventReasons=["mailbox_unknown","rejected","domain_invalid","null_mx","message_too_large","temporary","throttled",
  "dns_unavailable","connection_failed","tls_policy","expired","authorization_denied","recipient_suppressed","transport_unavailable",
  "handoff_unknown","complaint","attachment_rejected"] as const;
export interface MessageEvent {sequence:number;type:typeof eventTypes[number];occurredAt:string;recipientIndex:number|null;
  smtpCode:number|null;enhancedStatus:string|null;reason:typeof eventReasons[number]|null}
export interface MessagePage {items:Message[];next:string|null}
export interface MessageFilter {state:MessageState|"";sender:string;from:string;after:string;serviceId?:string}

const code=(x:unknown):x is string=>typeof x==="string"&&/^[a-z_]{1,64}$/.test(x);
const instantOrNull=(x:unknown):x is string|null=>x===null||validDate(x);
function messageRecipient(value:unknown):MessageRecipient{
  if(!value||typeof value!=="object")throw new ApiFailure(0);
  const x=value as Partial<MessageRecipient>;
  if(!(x.address===null||validAddress(x.address))||!oneOf(x.kind,["to","cc","bcc"] as const)||!oneOf(x.state,recipientStates)||
    !(x.replyCode===null||typeof x.replyCode==="number"&&Number.isInteger(x.replyCode)&&x.replyCode>=200&&x.replyCode<600)||
    !(x.enhancedStatus===null||typeof x.enhancedStatus==="string"&&/^[245]\.\d{1,3}\.\d{1,3}$/.test(x.enhancedStatus))||
    !(x.bounce===null||oneOf(x.bounce,["bounced","delayed"] as const)))throw new ApiFailure(0);
  return {address:x.address,kind:x.kind,state:x.state,replyCode:x.replyCode,enhancedStatus:x.enhancedStatus,bounce:x.bounce};
}
function messageDelivery(value:unknown):MessageDelivery{
  if(!value||typeof value!=="object")throw new ApiFailure(0);
  const x=value as Partial<MessageDelivery>;
  if(!kind(x.transport)||!oneOf(x.state,unitStates)||typeof x.attempts!=="number"||!Number.isSafeInteger(x.attempts)||x.attempts<0||
    !instantOrNull(x.nextAttemptAt)||!validDate(x.expiresAt)||!(x.reason===null||code(x.reason))||
    !(x.tls===null||x.tls===undefined||oneOf(x.tls,encryptions)))throw new ApiFailure(0);
  return {transport:x.transport,state:x.state,attempts:x.attempts,nextAttemptAt:x.nextAttemptAt,expiresAt:x.expiresAt,reason:x.reason,
    tls:x.tls??null};
}
function messageEvent(value:unknown):MessageEvent{
  if(!value||typeof value!=="object")throw new ApiFailure(0);
  const x=value as Partial<MessageEvent>;
  if(typeof x.sequence!=="number"||!Number.isSafeInteger(x.sequence)||x.sequence<1||!oneOf(x.type,eventTypes)||!validDate(x.occurredAt)||
    !(x.recipientIndex===null||typeof x.recipientIndex==="number"&&Number.isInteger(x.recipientIndex)&&x.recipientIndex>=0&&x.recipientIndex<20)||
    !(x.smtpCode===null||typeof x.smtpCode==="number"&&Number.isInteger(x.smtpCode)&&x.smtpCode>=200&&x.smtpCode<600)||
    !(x.enhancedStatus===null||typeof x.enhancedStatus==="string"&&/^[245]\.\d{1,3}\.\d{1,3}$/.test(x.enhancedStatus))||
    !(x.reason===null||oneOf(x.reason,eventReasons)))throw new ApiFailure(0);
  return {sequence:x.sequence,type:x.type,occurredAt:x.occurredAt,recipientIndex:x.recipientIndex,smtpCode:x.smtpCode,
    enhancedStatus:x.enhancedStatus,reason:x.reason};
}
function message(value:unknown):Message{
  if(!value||typeof value!=="object")throw new ApiFailure(0);
  const x=value as Partial<Message>;
  if(!nonemptyId(x.id)||!validDate(x.createdAt)||!oneOf(x.origin,["api_key","portal_test","mailbox"] as const)||!oneOf(x.state,messageStates)||
    !(x.failure===null||code(x.failure))||!validAddress(x.from)||!(x.subject===null||typeof x.subject==="string"&&x.subject.length<=200)||
    typeof x.retained!=="boolean"||!Array.isArray(x.recipients)||x.recipients.length>20||
    !Array.isArray(x.deliveries)||x.deliveries.length>20||
    !(x.events===undefined||Array.isArray(x.events)&&x.events.length<=1000))throw new ApiFailure(0);
  return {id:x.id,createdAt:x.createdAt,origin:x.origin,state:x.state,failure:x.failure,from:x.from,subject:x.subject,
    retained:x.retained,recipients:x.recipients.map(messageRecipient),deliveries:x.deliveries.map(messageDelivery),
    events:(x.events??[]).map(messageEvent),...serviceOf(x.serviceId)};
}
const messages="/api/admin/email/messages";
export const messagePageSize=25;
export async function listMessages(filter:MessageFilter):Promise<MessagePage>{
  if(filter.after&&!nonemptyId(filter.after)||filter.sender&&!nonemptyId(filter.sender))throw new ApiFailure(400);
  // The edge admits these parameters only, in this order.
  const query="?limit="+messagePageSize+(filter.after?"&after="+filter.after:"")+(filter.state?"&state="+filter.state:"")+
    (filter.sender?"&sender="+filter.sender:"")+(filter.from?"&from="+filter.from:"")+ofService(filter.serviceId);
  const v=await request(messages+query,"GET");
  if(!v||typeof v!=="object")throw new ApiFailure(0);
  const x=v as Partial<MessagePage>;
  if(!Array.isArray(x.items)||x.items.length>messagePageSize||!(x.next===null||nonemptyId(x.next)))throw new ApiFailure(0);
  return {items:x.items.map(message),next:x.next};
}
export async function readMessage(id:string):Promise<Message>{
  if(!nonemptyId(id))throw new ApiFailure(400);
  return message(await request(messages+"/"+id,"GET"));
}
export async function sendTestMessage(senderId:string,recipient:string):Promise<string>{
  if(!nonemptyId(senderId))throw new ApiFailure(400);
  const v=await request(messages+"/test","POST",{senderId,recipient},await token());
  const id=(v as {id?:unknown}|null)?.id;
  if(!nonemptyId(id))throw new ApiFailure(0);
  return id;
}

export const versionStates=["draft","published","retired"] as const;
export type VersionState=typeof versionStates[number];
export interface TemplateSummary extends Scoped {id:string;name:string;currentVersion:number|null;draftVersion:number|null;archived:boolean;revision:number}
export interface TemplateUsage {allSenders:boolean;senderIds:string[];allKeys:boolean;keyIds:string[]}
export interface VersionSummary {number:number;state:VersionState;revision:number;publishedAt:string|null}
export interface TemplateDetail extends TemplateSummary {usage:TemplateUsage;versions:VersionSummary[]}
export interface TemplateVersion extends VersionSummary {subject:string|null;htmlBody:string|null;textBody:string|null;textGenerated:boolean;
  sampleVariables:unknown;variables:string[];warnings:string[];lists:string[];flags:string[]}
export interface TemplatePreview {subject:string;htmlBody:string|null;textBody:string|null;textGenerated:boolean;warnings:string[]}
export type TemplateSource={subject:string;htmlBody:string;textBody:string;sampleVariables?:object};

const whole=(x:unknown):x is number=>typeof x==="number"&&Number.isSafeInteger(x)&&x>=0;
const numberOrNull=(x:unknown):x is number|null=>x===null||whole(x);
const textOrNull=(x:unknown):x is string|null=>x===null||typeof x==="string"&&x.length<=65536;
const names=(x:unknown):x is string[]=>Array.isArray(x)&&x.length<=1000&&x.every(y=>typeof y==="string"&&y.length<=600);
const ids=(x:unknown):x is string[]=>Array.isArray(x)&&x.length<=100&&x.every(nonemptyId);
function templateSummary(value:unknown):TemplateSummary{
  if(!value||typeof value!=="object")throw new ApiFailure(0);
  const x=value as Partial<TemplateSummary>;
  if(!nonemptyId(x.id)||typeof x.name!=="string"||x.name.length>80||!numberOrNull(x.currentVersion)||!numberOrNull(x.draftVersion)||
    typeof x.archived!=="boolean"||!whole(x.revision))throw new ApiFailure(0);
  return {id:x.id,name:x.name,currentVersion:x.currentVersion,draftVersion:x.draftVersion,archived:x.archived,revision:x.revision,
    ...serviceOf(x.serviceId)};
}
function versionSummary(value:unknown):VersionSummary{
  if(!value||typeof value!=="object")throw new ApiFailure(0);
  const x=value as Partial<VersionSummary>;
  if(!whole(x.number)||x.number<1||!oneOf(x.state,versionStates)||!whole(x.revision)||!instantOrNull(x.publishedAt))throw new ApiFailure(0);
  return {number:x.number,state:x.state,revision:x.revision,publishedAt:x.publishedAt};
}
function templateDetail(value:unknown):TemplateDetail{
  const summary=templateSummary(value),x=value as Partial<TemplateDetail>,usage=x.usage;
  if(!usage||typeof usage.allSenders!=="boolean"||!ids(usage.senderIds)||typeof usage.allKeys!=="boolean"||!ids(usage.keyIds)||
    !Array.isArray(x.versions)||x.versions.length>100)throw new ApiFailure(0);
  return {...summary,usage:{allSenders:usage.allSenders,senderIds:usage.senderIds,allKeys:usage.allKeys,keyIds:usage.keyIds},
    versions:x.versions.map(versionSummary)};
}
function templateVersion(value:unknown):TemplateVersion{
  const summary=versionSummary(value),x=value as Partial<TemplateVersion>;
  if(!textOrNull(x.subject)||!textOrNull(x.htmlBody)||!textOrNull(x.textBody)||typeof x.textGenerated!=="boolean"||
    !names(x.variables)||!names(x.warnings)||!names(x.lists)||!names(x.flags))throw new ApiFailure(0);
  return {...summary,subject:x.subject,htmlBody:x.htmlBody,textBody:x.textBody,textGenerated:x.textGenerated,
    sampleVariables:x.sampleVariables??null,variables:x.variables,warnings:x.warnings,lists:x.lists,flags:x.flags};
}
const templates="/api/admin/email/templates";
export const templatePageSize=100;
function templatePath(id:string,rest=""):string{
  if(!nonemptyId(id))throw new ApiFailure(400);
  return templates+"/"+id+rest;
}
export async function listTemplates(after?:string,serviceId?:string):Promise<TemplateSummary[]>{
  if(after&&!nonemptyId(after))throw new ApiFailure(400);
  const v=await request(templates+"?limit="+templatePageSize+(after?"&after="+after:"")+ofService(serviceId),"GET");
  if(!Array.isArray(v)||v.length>templatePageSize)throw new ApiFailure(0);
  return v.map(templateSummary);
}
const change=async(path:string,body:object)=>request(path,"POST",body,await token());
export async function createTemplate(name:string,serviceId?:string):Promise<TemplateDetail>{
  return templateDetail(await change(templates,{name,...into(serviceId)}));
}
export async function readTemplate(id:string):Promise<TemplateDetail>{return templateDetail(await request(templatePath(id),"GET"));}
export async function readTemplateVersion(id:string,number:number):Promise<TemplateVersion>{
  return templateVersion(await request(templatePath(id,"/versions/"+number),"GET"));
}
export async function createTemplateDraft(id:string,expectedRevision:number,fromVersion?:number):Promise<TemplateDetail>{
  return templateDetail(await change(templatePath(id,"/draft"),{expectedRevision,...(fromVersion?{fromVersion}:{})}));
}
export async function saveTemplateDraft(id:string,expectedRevision:number,source:TemplateSource):Promise<TemplateVersion>{
  return templateVersion(await change(templatePath(id,"/draft/save"),{expectedRevision,...source}));
}
export async function publishTemplate(id:string,expectedRevision:number):Promise<TemplateDetail>{
  return templateDetail(await change(templatePath(id,"/draft/publish"),{expectedRevision}));
}
export async function activateTemplateVersion(id:string,number:number,expectedRevision:number):Promise<TemplateDetail>{
  return templateDetail(await change(templatePath(id,"/versions/"+number+"/activate"),{expectedRevision}));
}
export async function retireTemplateVersion(id:string,number:number,expectedRevision:number):Promise<TemplateDetail>{
  return templateDetail(await change(templatePath(id,"/versions/"+number+"/retire"),{expectedRevision}));
}
export async function setTemplateUsage(id:string,expectedRevision:number,usage:TemplateUsage):Promise<TemplateDetail>{
  return templateDetail(await change(templatePath(id,"/usage"),{expectedRevision,...usage}));
}
export async function archiveTemplate(id:string,expectedRevision:number):Promise<TemplateDetail>{
  return templateDetail(await change(templatePath(id,"/archive"),{expectedRevision}));
}
export async function previewTemplate(id:string,version:number,variables:object):Promise<TemplatePreview>{
  const v=await change(templatePath(id,"/preview"),{version,variables}) as Partial<TemplatePreview>|null;
  if(!v||typeof v.subject!=="string"||!textOrNull(v.htmlBody)||!textOrNull(v.textBody)||typeof v.textGenerated!=="boolean"||
    !names(v.warnings))throw new ApiFailure(0);
  return {subject:v.subject,htmlBody:v.htmlBody,textBody:v.textBody,textGenerated:v.textGenerated,warnings:v.warnings};
}
export async function testTemplate(id:string,version:number,senderId:string,recipient:string,variables:object,requestId:string):Promise<string>{
  if(!nonemptyId(senderId))throw new ApiFailure(400);
  const v=await change(templatePath(id,"/test-send"),{version,senderId,recipient,variables,requestId});
  const sent=(v as {messageId?:unknown}|null)?.messageId;
  if(!nonemptyId(sent))throw new ApiFailure(0);
  return sent;
}

// Direct delivery, platform side (DeliveryPlatformEndpoints.cs).
export interface DirectLimits {destinationSessions:number;destinationPerMinute:number;addressSessions:number;tenantConcurrent:number;tenantPerMinute:number}
export const preflightChecks=["outbound_port","egress_address","reverse_dns","blocklist","bounce_host","spf","keys"] as const;
export type PreflightCheck=typeof preflightChecks[number];
export interface PreflightResult {check:PreflightCheck;outcome:"passed"|"failed"|"inconclusive";code:string}
export interface DirectCheck {node:string;checkedAt:string;passed:boolean;current:boolean;results:PreflightResult[]}
export interface DirectAddress {id:string;publicAddress:string;localAddress:string;ehloName:string;enabled:boolean;paused:boolean;
  staticConfirmed:boolean;revision:number;warmupStartedOn:string|null;warmupDay:number|null;sentToday:number;usable:boolean;checks:DirectCheck[]}
export interface DirectNode {name:string;localAddresses:string[]}
export interface DirectSettings {enabled:boolean;bounceHost:string|null;spfInclude:string|null;returnPathLabel:string;probeDomains:string[];
  blocklists:string[];limits:DirectLimits;warmupCaps:number[];revision:number;preflightRequestedAt:string|null;
  addresses:DirectAddress[];nodes:DirectNode[]}
export type DirectSettingsInput=Pick<DirectSettings,"bounceHost"|"spfInclude"|"returnPathLabel"|"probeDomains"|"blocklists"|"limits"|"warmupCaps">
  &{expectedRevision:number};
export interface DirectAddressInput {id?:string;publicAddress:string;localAddress:string;ehloName:string;enabled:boolean;paused:boolean;
  staticConfirmed:boolean;warmup:boolean;expectedRevision:number}

const nameOrNull=(x:unknown):x is string|null=>x===null||text(x,253);
const hostNames=(x:unknown):x is string[]=>Array.isArray(x)&&x.length<=50&&x.every(y=>text(y,253));
function directAddress(value:unknown):DirectAddress{
 const x=record(value);
 if(!nonemptyId(x.id)||!text(x.publicAddress,64)||!text(x.localAddress,64)||!text(x.ehloName,253)||typeof x.enabled!=="boolean"||
   typeof x.paused!=="boolean"||typeof x.staticConfirmed!=="boolean"||!nonnegative(x.revision)||
   !(x.warmupStartedOn===null||text(x.warmupStartedOn,10))||!(x.warmupDay===null||typeof x.warmupDay==="number"&&Number.isSafeInteger(x.warmupDay))||
   !nonnegative(x.sentToday)||typeof x.usable!=="boolean"||!Array.isArray(x.checks)||x.checks.length>100)throw new ApiFailure(0);
 return {id:x.id,publicAddress:x.publicAddress,localAddress:x.localAddress,ehloName:x.ehloName,enabled:x.enabled,paused:x.paused,
   staticConfirmed:x.staticConfirmed,revision:x.revision,warmupStartedOn:x.warmupStartedOn,warmupDay:x.warmupDay,sentToday:x.sentToday,
   usable:x.usable,checks:x.checks.map(directCheck)};
}
function directCheck(value:unknown):DirectCheck{
 const x=record(value);
 if(!text(x.node,63)||!validDate(x.checkedAt)||typeof x.passed!=="boolean"||typeof x.current!=="boolean"||
   !Array.isArray(x.results)||x.results.length>20)throw new ApiFailure(0);
 return {node:x.node,checkedAt:x.checkedAt as string,passed:x.passed,current:x.current,results:x.results.map(item=>{
   const r=record(item);
   if(!oneOf(r.check,preflightChecks)||!oneOf(r.outcome,["passed","failed","inconclusive"] as const)||!code(r.code))throw new ApiFailure(0);
   return {check:r.check,outcome:r.outcome,code:r.code};
 })};
}
function directSettings(value:unknown):DirectSettings{
 const x=record(value),limits=record(x.limits);
 const count=(key:keyof DirectLimits)=>{const n=limits[key];if(!nonnegative(n))throw new ApiFailure(0);return n;};
 if(typeof x.enabled!=="boolean"||!nameOrNull(x.bounceHost)||!nameOrNull(x.spfInclude)||!text(x.returnPathLabel,63)||
   !hostNames(x.probeDomains)||!hostNames(x.blocklists)||!Array.isArray(x.warmupCaps)||!x.warmupCaps.every(nonnegative)||
   !nonnegative(x.revision)||!(x.preflightRequestedAt===null||validDate(x.preflightRequestedAt))||
   !Array.isArray(x.addresses)||x.addresses.length>50||!Array.isArray(x.nodes)||x.nodes.length>100)throw new ApiFailure(0);
 return {enabled:x.enabled,bounceHost:x.bounceHost,spfInclude:x.spfInclude,returnPathLabel:x.returnPathLabel,probeDomains:x.probeDomains,
   blocklists:x.blocklists,limits:{destinationSessions:count("destinationSessions"),destinationPerMinute:count("destinationPerMinute"),
     addressSessions:count("addressSessions"),tenantConcurrent:count("tenantConcurrent"),tenantPerMinute:count("tenantPerMinute")},
   warmupCaps:x.warmupCaps,revision:x.revision,preflightRequestedAt:x.preflightRequestedAt as string|null,
   addresses:x.addresses.map(directAddress),nodes:x.nodes.map(item=>{
     const n=record(item);
     if(!text(n.name,63)||!hostNames(n.localAddresses))throw new ApiFailure(0);
     return {name:n.name,localAddresses:n.localAddresses};
   })};
}
async function directPost(path:string,body:unknown):Promise<DirectSettings>{
 return directSettings(await request(delivery+path,"POST",body,await token()));
}
export async function readDirectSettings():Promise<DirectSettings>{return directSettings(await request(delivery+"/settings","GET"));}
export const saveDirectSettings=(input:DirectSettingsInput)=>directPost("/settings",input);
export const enableDirect=(enabled:boolean,expectedRevision:number)=>directPost("/settings/enabled",{enabled,expectedRevision});
export const saveDirectAddress=(input:DirectAddressInput)=>directPost("/addresses",input);
export const requestPreflight=()=>directPost("/preflight",{});
export async function pauseDirect(organizationId:string,paused:boolean):Promise<DeliveryPolicy>{
 if(!nonemptyId(organizationId))throw new ApiFailure(400);
 return deliveryPolicy(await request(delivery+"/organizations/"+organizationId+"/pause","POST",{paused},await token()),organizationId);
}

// What the organization's sender domains need for direct delivery (SenderReadinessEndpoints.cs).
export const readinessRecords=["return_mx","spf","dmarc","dkim"] as const;
export type ReadinessRecord=typeof readinessRecords[number];
export interface SenderRecord {id:ReadinessRecord;name:string;type:"TXT"|"MX";value:string|null}
export interface SenderDomainReadiness {domainId:string;domain:string;ready:boolean;missing:ReadinessRecord[];checkedAt:string|null;records:SenderRecord[]}
export interface SenderReadinessView {bounceHost:string|null;spfInclude:string|null;returnPathLabel:string;domains:SenderDomainReadiness[]}
function senderReadiness(value:unknown):SenderReadinessView{
 const x=record(value);
 if(!nameOrNull(x.bounceHost)||!nameOrNull(x.spfInclude)||!text(x.returnPathLabel,63)||!Array.isArray(x.domains)||x.domains.length>1000)
   throw new ApiFailure(0);
 return {bounceHost:x.bounceHost,spfInclude:x.spfInclude,returnPathLabel:x.returnPathLabel,domains:x.domains.map(item=>{
   const d=record(item);
   if(!nonemptyId(d.domainId)||!text(d.domain,253)||typeof d.ready!=="boolean"||!Array.isArray(d.missing)||
     !d.missing.every(m=>oneOf(m,readinessRecords))||!(d.checkedAt===null||validDate(d.checkedAt))||
     !Array.isArray(d.records)||d.records.length>10)throw new ApiFailure(0);
   return {domainId:d.domainId,domain:d.domain,ready:d.ready,missing:d.missing as ReadinessRecord[],checkedAt:d.checkedAt as string|null,
     records:d.records.map(entry=>{
       const r=record(entry);
       if(!oneOf(r.id,readinessRecords)||!text(r.name,253)||!oneOf(r.type,["TXT","MX"] as const)||!(r.value===null||text(r.value,4096)))
         throw new ApiFailure(0);
       return {id:r.id,name:r.name,type:r.type,value:r.value};
     })};
 })};
}
const readinessPath="/api/admin/email/sender-readiness";
export async function readSenderReadiness():Promise<SenderReadinessView>{return senderReadiness(await request(readinessPath,"GET"));}
export async function checkSenderReadiness(domainId:string):Promise<SenderReadinessView>{
 if(!nonemptyId(domainId))throw new ApiFailure(400);
 return senderReadiness(await request(readinessPath+"/"+domainId+"/check","POST",{},await token()));
}

// Mailboxes, aliases, mailbox users and receiving domains (MailAdminEndpoints.cs). Never message content.
export type MailDomainState="disabled"|"pending_mx"|"active";
export interface MailDomain extends Scoped {domainId:string;name:string;verified:boolean;state:MailDomainState;
  postmasterMailboxId:string|null;catchAllMailboxId:string|null;mxCheckedAt:string|null}
export interface Mailbox extends Scoped {id:string;kind:"user"|"shared";address:string;displayName:string;ownerUserId:string|null;enabled:boolean;hold:boolean;
  usedBytes:number;quotaBytes:number;messages:number;quotaMessages:number;retentionDays:number|null}
export interface MailAccess {userId:string;read:boolean;write:boolean;sendAs:boolean}
export const mailFolders=["inbox","drafts","sent","trash","junk","archive",""] as const;
export interface MailArrival {receivedAt:string;size:number;junk:boolean;spf:string;dkim:string;dmarc:string;scanned:boolean}
export interface MailboxDetail {mailbox:Mailbox;grants:MailAccess[];folders:{folder:typeof mailFolders[number];messages:number;unread:number}[];recent:MailArrival[]}
export interface MailAlias extends Scoped {id:string;address:string;enabled:boolean;mailboxIds:string[]}
export interface MailUser {id:string;login:string;displayName:string;enabled:boolean}
export interface MailSettings {malwareScanRequired:boolean;maxMessageBytes:number;dmarcRejectToJunk:boolean;allowedSenders:string[];
  blockedSenders:string[];defaultQuotaBytes:number;defaultQuotaMessages:number;trashJunkDays:number;retentionDays:number|null;
  acceptPerMinute:number;version:number}
const count=(x:unknown):x is number=>typeof x==="number"&&Number.isSafeInteger(x)&&x>=0;
const optionalId=(x:unknown):x is string|null=>x===null||nonemptyId(x);
const list=<T>(x:unknown,maximum:number,read:(entry:unknown)=>T):T[]=>{
  if(!Array.isArray(x)||x.length>maximum)throw new ApiFailure(0);
  return x.map(read);
};
const object=<T>(x:unknown):Partial<T>=>{
  if(!x||typeof x!=="object")throw new ApiFailure(0);
  return x as Partial<T>;
};
function mailDomain(value:unknown):MailDomain{
  const x=object<MailDomain>(value);
  if(!nonemptyId(x.domainId)||!text(x.name,253)||typeof x.verified!=="boolean"||!oneOf(x.state,["disabled","pending_mx","active"] as const)||
    !optionalId(x.postmasterMailboxId)||!optionalId(x.catchAllMailboxId)||!(x.mxCheckedAt===null||validDate(x.mxCheckedAt)))throw new ApiFailure(0);
  return {domainId:x.domainId,name:x.name,verified:x.verified,state:x.state,postmasterMailboxId:x.postmasterMailboxId,
    catchAllMailboxId:x.catchAllMailboxId,mxCheckedAt:x.mxCheckedAt,...serviceOf(x.serviceId)};
}
function mailbox(value:unknown):Mailbox{
  const x=object<Mailbox>(value);
  if(!nonemptyId(x.id)||!oneOf(x.kind,["user","shared"] as const)||!text(x.address,254)||!text(x.displayName,100)||!optionalId(x.ownerUserId)||
    typeof x.enabled!=="boolean"||typeof x.hold!=="boolean"||!count(x.usedBytes)||!count(x.quotaBytes)||!count(x.messages)||
    !count(x.quotaMessages)||!(x.retentionDays===null||count(x.retentionDays)))throw new ApiFailure(0);
  return {id:x.id,kind:x.kind,address:x.address,displayName:x.displayName,ownerUserId:x.ownerUserId,enabled:x.enabled,hold:x.hold,
    usedBytes:x.usedBytes,quotaBytes:x.quotaBytes,messages:x.messages,quotaMessages:x.quotaMessages,retentionDays:x.retentionDays,
    ...serviceOf(x.serviceId)};
}
function mailboxDetail(value:unknown):MailboxDetail{
  const x=object<MailboxDetail>(value);
  return {mailbox:mailbox(x.mailbox),
    grants:list(x.grants,100,entry=>{
      const g=object<MailAccess>(entry);
      if(!nonemptyId(g.userId)||typeof g.read!=="boolean"||typeof g.write!=="boolean"||typeof g.sendAs!=="boolean")throw new ApiFailure(0);
      return {userId:g.userId,read:g.read,write:g.write,sendAs:g.sendAs};
    }),
    folders:list(x.folders,1000,entry=>{
      const f=object<MailboxDetail["folders"][number]>(entry);
      if(!oneOf(f.folder,mailFolders)||!count(f.messages)||!count(f.unread))throw new ApiFailure(0);
      return {folder:f.folder,messages:f.messages,unread:f.unread};
    }),
    recent:list(x.recent,100,entry=>{
      const r=object<MailArrival>(entry);
      if(!validDate(r.receivedAt)||!count(r.size)||typeof r.junk!=="boolean"||!text(r.spf,16)||!text(r.dkim,16)||!text(r.dmarc,16)||
        typeof r.scanned!=="boolean")throw new ApiFailure(0);
      return {receivedAt:r.receivedAt,size:r.size,junk:r.junk,spf:r.spf,dkim:r.dkim,dmarc:r.dmarc,scanned:r.scanned};
    })};
}
function mailAlias(value:unknown):MailAlias{
  const x=object<MailAlias>(value);
  if(!nonemptyId(x.id)||!text(x.address,254)||typeof x.enabled!=="boolean")throw new ApiFailure(0);
  return {id:x.id,address:x.address,enabled:x.enabled,mailboxIds:list(x.mailboxIds,100,id=>{if(!nonemptyId(id))throw new ApiFailure(0);return id;}),
    ...serviceOf(x.serviceId)};
}
function mailUser(value:unknown):MailUser{
  const x=object<MailUser>(value);
  if(!nonemptyId(x.id)||!text(x.login,128)||!text(x.displayName,100)||typeof x.enabled!=="boolean")throw new ApiFailure(0);
  return {id:x.id,login:x.login,displayName:x.displayName,enabled:x.enabled};
}
function mailSettings(value:unknown):MailSettings{
  const x=object<MailSettings>(value);
  const rules=(v:unknown)=>list(v,100,entry=>{if(!text(entry,254))throw new ApiFailure(0);return entry;});
  if(typeof x.malwareScanRequired!=="boolean"||!count(x.maxMessageBytes)||typeof x.dmarcRejectToJunk!=="boolean"||!count(x.defaultQuotaBytes)||
    !count(x.defaultQuotaMessages)||!count(x.trashJunkDays)||!(x.retentionDays===null||count(x.retentionDays))||!count(x.acceptPerMinute)||
    !count(x.version))throw new ApiFailure(0);
  return {malwareScanRequired:x.malwareScanRequired,maxMessageBytes:x.maxMessageBytes,dmarcRejectToJunk:x.dmarcRejectToJunk,
    allowedSenders:rules(x.allowedSenders),blockedSenders:rules(x.blockedSenders),defaultQuotaBytes:x.defaultQuotaBytes,
    defaultQuotaMessages:x.defaultQuotaMessages,trashJunkDays:x.trashJunkDays,retentionDays:x.retentionDays,
    acceptPerMinute:x.acceptPerMinute,version:x.version};
}
const mail="/api/admin/mail";
const mailId=(id:string)=>{if(!nonemptyId(id))throw new ApiFailure(400);return id;};
const mailPost=async(path:string,body:unknown)=>request(mail+path,"POST",body,await token());
const created=(value:unknown)=>{const x=object<{id:string}>(value);if(!nonemptyId(x.id))throw new ApiFailure(0);return x.id;};
export async function listMailDomains(serviceId?:string):Promise<{mxHost:string|null;domains:MailDomain[]}>{
  const x=object<{mxHost:unknown;domains:unknown}>(await request(mail+"/domains"+ofService(serviceId,"?"),"GET"));
  if(!(x.mxHost===null||text(x.mxHost,253)))throw new ApiFailure(0);
  return {mxHost:x.mxHost,domains:list(x.domains,1000,mailDomain)};
}
export async function enableMailDomain(id:string,postmasterMailboxId:string){await mailPost("/domains/"+mailId(id)+"/enable",{postmasterMailboxId});}
export async function checkMailDomain(id:string){await mailPost("/domains/"+mailId(id)+"/check",{});}
export async function disableMailDomain(id:string){await mailPost("/domains/"+mailId(id)+"/disable",{});}
export async function setCatchAll(id:string,mailboxId:string|null){await mailPost("/domains/"+mailId(id)+"/catch-all",{mailboxId});}
export async function listMailboxes(serviceId?:string):Promise<Mailbox[]>{
  return list(object<{mailboxes:unknown}>(await request(mail+"/mailboxes"+ofService(serviceId,"?"),"GET")).mailboxes,10000,mailbox);
}
export async function readMailbox(id:string):Promise<MailboxDetail>{return mailboxDetail(await request(mail+"/mailboxes/"+mailId(id),"GET"));}
export interface NewMailbox {domainId:string;localPart:string;kind:"user"|"shared";displayName:string;ownerUserId:string|null;
  quotaBytes:number|null;reuseDeletedAddress:boolean}
export async function createMailbox(value:NewMailbox){return created(await mailPost("/mailboxes",value));}
export interface MailboxChanges {displayName:string;enabled:boolean;hold:boolean;quotaBytes:number;quotaMessages:number;
  retentionDays:number|null;ownerUserId:string|null}
export async function updateMailbox(id:string,value:MailboxChanges){await mailPost("/mailboxes/"+mailId(id),value);}
export async function deleteMailbox(id:string){await mailPost("/mailboxes/"+mailId(id)+"/delete",{});}
export async function setMailboxAccess(id:string,value:MailAccess){await mailPost("/mailboxes/"+mailId(id)+"/access",value);}
export async function listAliases(serviceId?:string):Promise<MailAlias[]>{
  return list(object<{aliases:unknown}>(await request(mail+"/aliases"+ofService(serviceId,"?"),"GET")).aliases,10000,mailAlias);
}
export async function createAlias(value:{domainId:string;localPart:string;mailboxIds:string[];reuseDeletedAddress:boolean}){
  return created(await mailPost("/aliases",value));
}
export async function updateAlias(id:string,enabled:boolean,mailboxIds:string[]){await mailPost("/aliases/"+mailId(id),{enabled,mailboxIds});}
export async function deleteAlias(id:string){await mailPost("/aliases/"+mailId(id)+"/delete",{});}
export async function listMailUsers():Promise<MailUser[]>{
  return list(object<{users:unknown}>(await request(mail+"/users","GET")).users,10000,mailUser);
}
export async function createMailUser(login:string,displayName:string){return created(await mailPost("/users",{login,displayName}));}
export async function updateMailUser(id:string,displayName:string,enabled:boolean){await mailPost("/users/"+mailId(id),{displayName,enabled});}
export type MailScope="imap"|"smtp"|"rest";
export interface AppPassword {id:string;name:string;scopes:MailScope[];createdAt:string;expiresAt:string|null;revokedAt:string|null;
  lastUsedAt:string|null;lastUsedProtocol:string|null}
export interface MailServer {host:string;port:number}
export interface MailConnection {imap:MailServer|null;submission:(MailServer&{startTlsPort:number})|null}
const optionalDate=(x:unknown):x is string|null=>x===null||validDate(x);
function appPassword(value:unknown):AppPassword{
  const x=object<AppPassword>(value);
  if(!nonemptyId(x.id)||!text(x.name,100)||!validDate(x.createdAt)||!optionalDate(x.expiresAt)||!optionalDate(x.revokedAt)||
    !optionalDate(x.lastUsedAt)||!(x.lastUsedProtocol===null||text(x.lastUsedProtocol,8)))throw new ApiFailure(0);
  return {id:x.id,name:x.name,createdAt:x.createdAt,expiresAt:x.expiresAt,revokedAt:x.revokedAt,lastUsedAt:x.lastUsedAt,
    lastUsedProtocol:x.lastUsedProtocol,scopes:list(x.scopes,3,scope=>{if(!oneOf(scope,["imap","smtp","rest"] as const))throw new ApiFailure(0);return scope;})};
}
function mailServer(value:unknown):MailServer|null{
  if(value===null)return null;
  const x=object<MailServer>(value);
  if(!text(x.host,253)||!count(x.port))throw new ApiFailure(0);
  return {host:x.host,port:x.port};
}
function mailConnection(value:unknown):MailConnection{
  const x=object<{imap:unknown;submission:{startTlsPort?:unknown}|null}>(value);
  const outgoing=mailServer(x.submission),startTls=x.submission?.startTlsPort;
  if(outgoing&&!count(startTls))throw new ApiFailure(0);
  return {imap:mailServer(x.imap),submission:outgoing?{...outgoing,startTlsPort:startTls as number}:null};
}
export async function readMailConnection():Promise<MailConnection>{return mailConnection(await request(mail+"/connection","GET"));}
export async function listAppPasswords(userId:string):Promise<AppPassword[]>{
  return list(object<{appPasswords:unknown}>(await request(mail+"/users/"+mailId(userId)+"/app-passwords","GET")).appPasswords,100,appPassword);
}
/** The password is returned only here. */
export async function createAppPassword(userId:string,name:string,scopes:MailScope[],expiresInDays:number|null){
  const x=object<{password:string}>(await mailPost("/users/"+mailId(userId)+"/app-passwords",{name,scopes,expiresInDays}));
  if(!text(x.password,200))throw new ApiFailure(0);
  return x.password;
}
export async function revokeAppPassword(id:string){await mailPost("/app-passwords/"+mailId(id)+"/revoke",{});}
export async function readMailSettings():Promise<MailSettings>{return mailSettings(await request(mail+"/settings","GET"));}
export async function saveMailSettings(value:MailSettings){await mailPost("/settings",value);}

export interface IdentityProvider {id:string;name:string;issuer:string;clientId:string|null;audiences:string[];requiredScope:string|null;
  algorithms:string[];linkByEmail:boolean;enabled:boolean}
export type IdentityProviderValue=Omit<IdentityProvider,"id">;
export const signingAlgorithms=["RS256","RS384","RS512","PS256","PS384","PS512","ES256","ES384","ES512"] as const;
const optionalText=(x:unknown,maximum:number):x is string|null=>x===null||text(x,maximum);
const httpsUrl=(x:unknown):x is string=>text(x,4096)&&x.startsWith("https://");
function identityProvider(value:unknown):IdentityProvider{
  const x=object<IdentityProvider>(value);
  if(!nonemptyId(x.id)||!text(x.name,100)||!httpsUrl(x.issuer)||!optionalText(x.clientId,255)||!optionalText(x.requiredScope,100)||
    typeof x.linkByEmail!=="boolean"||typeof x.enabled!=="boolean")throw new ApiFailure(0);
  return {id:x.id,name:x.name,issuer:x.issuer,clientId:x.clientId,requiredScope:x.requiredScope,linkByEmail:x.linkByEmail,enabled:x.enabled,
    audiences:list(x.audiences,10,entry=>{if(!text(entry,255))throw new ApiFailure(0);return entry;}),
    algorithms:list(x.algorithms,signingAlgorithms.length,entry=>{if(!oneOf(entry,signingAlgorithms))throw new ApiFailure(0);return entry;})};
}
export async function listIdentityProviders():Promise<{redirectUri:string|null;userPageUrl:string|null;providers:IdentityProvider[]}>{
  const x=object<{redirectUri:unknown;userPageUrl:unknown;providers:unknown}>(await request(mail+"/identity-providers","GET"));
  if(!(x.redirectUri===null||httpsUrl(x.redirectUri))||!(x.userPageUrl===null||httpsUrl(x.userPageUrl)))throw new ApiFailure(0);
  return {redirectUri:x.redirectUri,userPageUrl:x.userPageUrl,providers:list(x.providers,100,identityProvider)};
}
export async function createIdentityProvider(value:IdentityProviderValue){await mailPost("/identity-providers",value);}
export async function updateIdentityProvider(id:string,value:IdentityProviderValue){await mailPost("/identity-providers/"+mailId(id),value);}
export async function deleteIdentityProvider(id:string){await mailPost("/identity-providers/"+mailId(id)+"/delete",{});}
export async function checkIdentityProvider(id:string):Promise<boolean>{
  const x=object<{reachable:unknown}>(await mailPost("/identity-providers/"+mailId(id)+"/check",{}));
  if(typeof x.reachable!=="boolean")throw new ApiFailure(0);
  return x.reachable;
}
/** The code is returned only here. */
export async function createInvitation(userId:string):Promise<{code:string;expiresAt:string;url:string}>{
  const x=object<{code:string;expiresAt:string;url:string}>(await mailPost("/users/"+mailId(userId)+"/invitations",{}));
  if(!text(x.code,100)||!validDate(x.expiresAt)||!httpsUrl(x.url))throw new ApiFailure(0);
  return {code:x.code,expiresAt:x.expiresAt,url:x.url};
}
export interface LinkedIdentity {id:string;providerId:string;providerName:string;subject:string;createdBy:string;createdAt:string;lastUsedAt:string|null}
function linkedIdentity(value:unknown):LinkedIdentity{
  const x=object<LinkedIdentity>(value);
  if(!nonemptyId(x.id)||!nonemptyId(x.providerId)||!text(x.providerName,100)||!text(x.subject,255)||!text(x.createdBy,32)||
    !validDate(x.createdAt)||!optionalDate(x.lastUsedAt))throw new ApiFailure(0);
  return {id:x.id,providerId:x.providerId,providerName:x.providerName,subject:x.subject,createdBy:x.createdBy,createdAt:x.createdAt,lastUsedAt:x.lastUsedAt};
}
export async function listIdentities(userId:string):Promise<LinkedIdentity[]>{
  return list(object<{identities:unknown}>(await request(mail+"/users/"+mailId(userId)+"/identities","GET")).identities,100,linkedIdentity);
}
export async function linkIdentity(userId:string,providerId:string,subject:string){
  await mailPost("/users/"+mailId(userId)+"/identities",{providerId:mailId(providerId),subject});
}
export async function unlinkIdentity(id:string){await mailPost("/identities/"+mailId(id)+"/delete",{});}

// The mail settings page of a mail user. It never calls the administration.
const user="/api/user";
export interface MailUserSession {address:string;displayName:string;csrfToken:string;connection:MailConnection}
export async function mailUserSession():Promise<MailUserSession|null>{
  let value:unknown;
  try{value=await request(user+"/session","GET");}
  catch(failure){if(failure instanceof ApiFailure&&failure.status===401)return null;throw failure;}
  const x=object<MailUserSession>(value);
  if(!text(x.address,254)||!text(x.displayName,100)||!text(x.csrfToken,200))throw new ApiFailure(0);
  return {address:x.address,displayName:x.displayName,csrfToken:x.csrfToken,connection:mailConnection(x.connection)};
}
export async function mailSignInOptions(address:string):Promise<{id:string;name:string}[]>{
  const x=object<{providers:unknown}>(await request(user+"/sign-in/options","POST",{address},null));
  return list(x.providers,100,entry=>{
    const provider=object<{id:string;name:string}>(entry);
    if(!nonemptyId(provider.id)||!text(provider.name,100))throw new ApiFailure(0);
    return {id:provider.id,name:provider.name};
  });
}
export async function redeemInvitation(address:string,code:string){await request(user+"/invitation","POST",{address,code},null);}
/** The address at the identity provider where the sign-in continues. */
export async function startProviderSignIn(address:string,providerId:string):Promise<string>{
  const x=object<{url:unknown}>(await request(user+"/oidc/start","POST",{address,providerId:mailId(providerId)},null));
  if(!httpsUrl(x.url))throw new ApiFailure(0);
  return x.url;
}
export async function unlinkedIdentifier():Promise<string|null>{
  try{
    const x=object<{subject:unknown}>(await request(user+"/oidc/unlinked","GET"));
    return text(x.subject,255)?x.subject:null;
  }catch(failure){if(failure instanceof ApiFailure&&failure.status===404)return null;throw failure;}
}
export async function ownAppPasswords():Promise<AppPassword[]>{
  return list(object<{appPasswords:unknown}>(await request(user+"/app-passwords","GET")).appPasswords,100,appPassword);
}
/** The password is returned only here. */
export async function createOwnAppPassword(csrf:string,name:string,scopes:MailScope[],expiresInDays:number|null){
  const x=object<{password:string}>(await request(user+"/app-passwords","POST",{name,scopes,expiresInDays},csrf));
  if(!text(x.password,200))throw new ApiFailure(0);
  return x.password;
}
export async function revokeOwnAppPassword(csrf:string,id:string){await request(user+"/app-passwords/"+mailId(id)+"/revoke","POST",{},csrf);}
export async function mailUserSignOut(csrf:string){await request(user+"/sign-out","POST",{},csrf);}

// Azure Marketplace: sign-in with Microsoft Entra ID and the subscription.
const entra=auth+"/entra";
export const validObjectId=(value:string)=>uuid.test(value.trim());
/** False where the server has no marketplace, or cannot say. */
export async function entraOffered():Promise<boolean>{
 try{return (await request(entra,"GET") as {enabled?:unknown}|null)?.enabled===true;}
 catch{return false;}
}
export async function entraStart():Promise<string>{
 const x=await request(entra+"/start","POST",{},await token()) as {url?:unknown}|null;
 if(!x||typeof x.url!=="string"||x.url.length>4000||!/^https?:\/\//.test(x.url))throw new ApiFailure(0);
 return x.url;
}
export interface EntraPending {step:"choose"|"code"|"unknown";organizations:{id:string;name:string}[];entraTenantId:string;entraObjectId:string}
/** What a sign-in with Microsoft still needs, or null when none is waiting. */
export async function entraPending():Promise<EntraPending|null>{
 let value:unknown;
 try{value=await request(entra+"/pending","GET");}
 catch(error){if(error instanceof ApiFailure&&error.status===404)return null;throw error;}
 const x=value as Partial<EntraPending>|null;
 if(!x||(x.step!=="choose"&&x.step!=="code"&&x.step!=="unknown")||!nonemptyId(x.entraTenantId)||!nonemptyId(x.entraObjectId)||
   !Array.isArray(x.organizations)||x.organizations.length>50||
   !x.organizations.every(o=>nonemptyId(o?.id)&&typeof o.name==="string"&&o.name.length<=200))throw new ApiFailure(0);
 return {step:x.step,entraTenantId:x.entraTenantId,entraObjectId:x.entraObjectId,
   organizations:x.organizations.map(o=>({id:o.id,name:o.name}))};
}
export async function entraSelect(organizationId:string):Promise<void>{
 if(!nonemptyId(organizationId))throw new ApiFailure(400);
 await request(entra+"/select","POST",{organizationId},await token());
}
export async function entraCancel():Promise<void>{
 await request(entra+"/cancel","POST",{},await token());
}
export async function entraSecondFactor(code:string):Promise<void>{
 await request(entra+"/second-factor","POST",{code},await token());
}
export async function addEntraAdministrator(tenantId:string,objectId:string,label:string):Promise<Administrator>{
 if(!validObjectId(objectId)||label.length>320)throw new ApiFailure(400);
 const x=administrator(await request(administrators+"/entra","POST",
   {objectId:objectId.trim(),...(label.trim()?{label:label.trim()}:{})},await token()),tenantId);
 if(!x.enabled||!x.entra||x.isPlatformAdministrator)throw new ApiFailure(0);
 return x;
}

export type SubscriptionState="pending"|"active"|"suspended"|"unsubscribed";
export interface Allowance {includedQuantity:number;usedQuantity:number;remainingQuantity:number;billableQuantity:number;periodStart:string|null;periodEnd:string|null}
/** The billing service's own figures. Null is not given: nothing is worked out here. */
export interface Rating {ratedPau:number|null;includedQuantity:number|null;billableQuantity:number|null}
/** Lost: the billing service will never take it. */
export interface UsageReport {meter:string;tagCode:string;quantity:number;createdAt:string;reportedAt:string|null;error:string|null;rating:Rating|null;lost:boolean}
export interface MeterUsage {meter:string|null;tagCode:string|null;allowance:Allowance|null;reportedUnits:number;pendingUnits:number}
export interface TagUsage extends Rating {meter:string|null;tagCode:string;quantity:number|null}
export interface UsageDay {date:string;tags:TagUsage[];usageEvent:{quantity:number|null;status:string|null;feePau:number|null;latePau:number|null}|null}
/** What one service was counted in the current period: a quantity, never a cost. */
export interface ServiceUsage {serviceId:string;name:string;archived:boolean;meter:string;units:number}
/** The recurring fee as the billing service gave it. An older one gives none. */
export interface Fee {accrual:string|null;monthlyPau:number|null;accruedPau:number|null;periodStart:string|null;periodEnd:string|null}
export interface Subscription {subscriptionId:string;state:SubscriptionState;planId:string|null;seats:number|null;isTest:boolean;
  isFreeTrial:boolean;termStart:string|null;termEnd:string|null;statusCheckedAt:string|null;statusError:string|null;
  meters:MeterUsage[];billed:boolean|null;usageReadAt:string|null;days:UsageDay[];reports:UsageReport[];services:ServiceUsage[];fee:Fee|null}
export interface ListedSubscription {subscriptionId:string;organizationName:string|null;state:SubscriptionState;planId:string|null;
  isTest:boolean;problem:string|null;confirmError:string|null;statusError:string|null;statusCheckedAt:string|null;reportError:string|null;
  usageReadError:string|null;usageReadAt:string|null;pending:{meter:string;units:number;oldestAt:string|null}[];
  lost:{meter:string;units:number;oldestAt:string|null}[];allowances:(Allowance&{tagCode:string})[];days:UsageDay[]}
const subscriptionStates:readonly string[]=["pending","active","suspended","unsubscribed"];
const shortText=(x:unknown,max=400)=>typeof x==="string"&&x.length<=max?x:null;
const moment=(x:unknown)=>validDate(x)?x:null;
const quantity=(x:unknown):number=>{if(typeof x!=="number"||!Number.isFinite(x)||x<0)throw new ApiFailure(0);return x;};
function state(x:unknown):SubscriptionState{
 if(typeof x!=="string"||!subscriptionStates.includes(x))throw new ApiFailure(0);
 return x as SubscriptionState;
}
type Item=Record<string,unknown>;
const items=(x:unknown,maximum:number):Item[]=>{
  if(!Array.isArray(x)||x.length>maximum||!x.every(o=>o!==null&&typeof o==="object"))throw new ApiFailure(0);
  return x as Item[];
};
const amount=(x:unknown):number|null=>x===null||x===undefined?null:quantity(x);
const rating=(x:Item):Rating=>({ratedPau:amount(x.ratedPau),includedQuantity:amount(x.includedQuantity),
  billableQuantity:amount(x.billableQuantity)});
const allowanceOf=(a:Item):Allowance=>({includedQuantity:quantity(a.includedQuantity),usedQuantity:quantity(a.usedQuantity),
  remainingQuantity:quantity(a.remainingQuantity),billableQuantity:quantity(a.billableQuantity),periodStart:moment(a.periodStart),
  periodEnd:moment(a.periodEnd)});
function required(x:unknown):string{
  const text=shortText(x);
  if(text===null)throw new ApiFailure(0);
  return text;
}
const usageDays=(x:unknown):UsageDay[]=>items(x,100).map(day=>{
  const sent=day.usageEvent as Item|null|undefined;
  return {date:required(day.date),
    tags:items(day.tags??[],20).map(t=>({meter:shortText(t.meter,40),tagCode:required(t.tagCode),quantity:amount(t.quantity),...rating(t)})),
    usageEvent:sent?{quantity:amount(sent.quantity),status:shortText(sent.status,40),feePau:amount(sent.feePau),
      latePau:amount(sent.latePau)}:null};
});
export async function readSubscription():Promise<Subscription>{
  const x=await request("/api/admin/marketplace/subscription","GET") as Item|null;
  if(!x||typeof x.subscriptionId!=="string")throw new ApiFailure(0);
  return {subscriptionId:x.subscriptionId,state:state(x.state),planId:shortText(x.planId),
    seats:typeof x.seats==="number"?x.seats:null,isTest:x.isTest===true,isFreeTrial:x.isFreeTrial===true,
    termStart:moment(x.termStart),termEnd:moment(x.termEnd),statusCheckedAt:moment(x.statusCheckedAt),
    statusError:shortText(x.statusError,100),
    meters:items(x.meters,20).map(m=>({meter:shortText(m.meter,40),tagCode:shortText(m.tagCode),
      allowance:m.allowance?allowanceOf(m.allowance as Item):null,
      reportedUnits:quantity(m.reportedUnits),pendingUnits:quantity(m.pendingUnits)})),
    billed:typeof x.billed==="boolean"?x.billed:null,usageReadAt:moment(x.usageReadAt),days:usageDays(x.days),
    services:items(x.services??[],1000).map(s=>({serviceId:required(s.serviceId),name:required(s.name),archived:s.archived===true,
      meter:required(s.meter),units:quantity(s.units)})),
    fee:x.fee?((f:Item)=>({accrual:shortText(f.accrual,64),monthlyPau:amount(f.monthlyPau),accruedPau:amount(f.accruedPau),
      periodStart:moment(f.periodStart),periodEnd:moment(f.periodEnd)}))(x.fee as Item):null,
    reports:items(x.reports,50).map(r=>{
      if(!validDate(r.createdAt))throw new ApiFailure(0);
      return {meter:required(r.meter),tagCode:required(r.tagCode),quantity:quantity(r.quantity),createdAt:r.createdAt,
        reportedAt:moment(r.reportedAt),error:shortText(r.error,100),rating:r.rating?rating(r.rating as Item):null,lost:r.lost===true};
    })};
}
export async function listSubscriptions():Promise<ListedSubscription[]>{
 return items(await request("/api/admin/marketplace/subscriptions","GET"),500).map(x=>{
   if(typeof x.subscriptionId!=="string")throw new ApiFailure(0);
   return {subscriptionId:x.subscriptionId,organizationName:shortText(x.organizationName),state:state(x.state),planId:shortText(x.planId),
     isTest:x.isTest===true,problem:shortText(x.problem,100),confirmError:shortText(x.confirmError,100),statusError:shortText(x.statusError,100),
     statusCheckedAt:moment(x.statusCheckedAt),reportError:shortText(x.reportError,100),
     usageReadError:shortText(x.usageReadError,100),usageReadAt:moment(x.usageReadAt),
     pending:items(x.pending,20).map(p=>({meter:required(p.meter),units:quantity(p.units),oldestAt:moment(p.oldestAt)})),
     lost:items(x.lost??[],20).map(p=>({meter:required(p.meter),units:quantity(p.units),oldestAt:moment(p.oldestAt)})),
     allowances:items(x.allowances,20).map(a=>({tagCode:required(a.tagCode),...allowanceOf(a)})),days:usageDays(x.days)};
 });
}
// What an organization may send, its delivery results and its pause (015).
export interface SendingPause {since:string;automatic:boolean;reason:string|null;answered:number|null;failures:number|null;complaints:number|null}
export interface SendingUse {lastHour:number;lastDay:number}
export type SendingLevel="starting"|"standard";
export interface SendingEvent {at:string;action:string;reason:string|null;answered:number|null;failures:number|null;complaints:number|null}
export interface ComplaintFigures {answered:number;complaints:number}
export interface SendingView {level:SendingLevel;limits:{perHour:number;perDay:number;perMessage:number};used:SendingUse;
  failures:{answered:number;permanent:number;windowHours:number;minimumAnswered:number;minimumFailures:number;percent:number;automaticPause:boolean};
  complaints:ComplaintFigures&{windowHours:number;minimumComplaints:number;perMille:number};
  paused:SendingPause|null;history:SendingEvent[]}
export const sendingSettingNames=["startingPerHour","startingPerDay","standardPerHour","standardPerDay","perMessage","windowHours",
  "minimumSample","minimumHard","hardPercent","complaintWindowHours","minimumComplaints","complaintPerMille"] as const;
export type SendingSettingName=typeof sendingSettingNames[number];
export type SendingSettings=Record<SendingSettingName,number>&{autoPause:boolean;version:number};
export interface SendingOrganization {organizationId:string;organizationName:string;level:SendingLevel;perHour:number;perDay:number;
  ownPerHour:number|null;ownPerDay:number|null;used:SendingUse;failures:{answered:number;permanent:number};
  complaints:ComplaintFigures;contentRefused:{lastDay:number;lastMonth:number};
  contentUnchecked:{lastDay:number;lastMonth:number};paused:SendingPause|null;version:number}
export interface SendingChange extends SendingEvent {organizationId:string|null;organizationName:string|null;by:string|null}
export interface SendingOverview {settings:SendingSettings;organizations:SendingOrganization[];history:SendingChange[]}
function level(x:unknown):SendingLevel{if(x!=="starting"&&x!=="standard")throw new ApiFailure(0);return x;}
function entry(x:unknown):Item{if(x===null||typeof x!=="object"||Array.isArray(x))throw new ApiFailure(0);return x as Item;}
const used=(x:unknown):SendingUse=>{const u=entry(x);return {lastHour:quantity(u.lastHour),lastDay:quantity(u.lastDay)};};
function pause(x:unknown):SendingPause|null{
  if(x===null||x===undefined)return null;
  const p=entry(x);
  if(!validDate(p.since)||typeof p.automatic!=="boolean")throw new ApiFailure(0);
  return {since:p.since,automatic:p.automatic,reason:shortText(p.reason,500),answered:amount(p.answered),failures:amount(p.failures),
    complaints:amount(p.complaints)};
}
function sendingEvent(x:Item):SendingEvent{
  if(!validDate(x.at))throw new ApiFailure(0);
  const details=x.details&&typeof x.details==="object"?x.details as Item:x;
  return {at:x.at,action:required(x.action),reason:shortText(x.reason,500),answered:amount(details.answered),failures:amount(details.failures),
    complaints:amount(details.complaints)};
}
export async function readSending():Promise<SendingView>{
  const x=entry(await request("/api/admin/email/sending","GET"));
  const limits=entry(x.limits),failures=entry(x.failures),complaints=entry(x.complaints);
  return {level:level(x.level),
    limits:{perHour:quantity(limits.perHour),perDay:quantity(limits.perDay),perMessage:quantity(limits.perMessage)},used:used(x.used),
    failures:{answered:quantity(failures.answered),permanent:quantity(failures.permanent),windowHours:quantity(failures.windowHours),
      minimumAnswered:quantity(failures.minimumAnswered),minimumFailures:quantity(failures.minimumFailures),
      percent:quantity(failures.percent),automaticPause:failures.automaticPause===true},
    complaints:{...complaintFigures(complaints),windowHours:quantity(complaints.windowHours),
      minimumComplaints:quantity(complaints.minimumComplaints),perMille:quantity(complaints.perMille)},
    paused:pause(x.paused),history:items(x.history,20).map(sendingEvent)};
}
const complaintFigures=(x:Item):ComplaintFigures=>({answered:quantity(x.answered),complaints:quantity(x.complaints)});
const platformSending="/api/admin/platform/sending";
export async function readSendingOverview():Promise<SendingOverview>{
  const x=entry(await request(platformSending,"GET")),s=entry(x.settings);
  const settings={autoPause:s.autoPause===true,version:quantity(s.version)} as SendingSettings;
  for(const name of sendingSettingNames)settings[name]=quantity(s[name]);
  return {settings,
    organizations:items(x.organizations,500).map(o=>{
      const failures=entry(o.failures),refused=entry(o.contentRefused),unchecked=entry(o.contentUnchecked);
      return {organizationId:required(o.organizationId),organizationName:required(o.organizationName),level:level(o.level),
        perHour:quantity(o.perHour),perDay:quantity(o.perDay),ownPerHour:amount(o.ownPerHour),ownPerDay:amount(o.ownPerDay),
        used:used(o.used),failures:{answered:quantity(failures.answered),permanent:quantity(failures.permanent)},
        complaints:complaintFigures(entry(o.complaints)),
        contentRefused:{lastDay:quantity(refused.lastDay),lastMonth:quantity(refused.lastMonth)},
        contentUnchecked:{lastDay:quantity(unchecked.lastDay),lastMonth:quantity(unchecked.lastMonth)},
        paused:pause(o.paused),version:quantity(o.version)};
    }),
    history:items(x.history,100).map(h=>({...sendingEvent(h),organizationId:shortText(h.organizationId,40),
      organizationName:shortText(h.organizationName),by:shortText(h.by,254)}))};
}
export async function saveSendingSettings(settings:SendingSettings){
  await request(platformSending+"/settings","POST",settings,await token());
}
const sendingOrganization=(id:string)=>platformSending+"/organizations/"+encodeURIComponent(id);
export async function saveSendingLimits(id:string,limits:{level:SendingLevel;perHour:number|null;perDay:number|null;version:number}){
  await request(sendingOrganization(id)+"/limits","POST",limits,await token());
}
export async function pauseSending(id:string,reason:string,version:number){
  await request(sendingOrganization(id)+"/pause","POST",{reason,version},await token());
}
export async function releaseSending(id:string,reason:string,version:number){
  await request(sendingOrganization(id)+"/release","POST",{reason,version},await token());
}
// The feedback providers whose spam complaint reports are believed, for the operator.
export interface FeedbackProviders {providers:string[];addresses:string[];bounceHost:string|null;version:number}
const feedbackProviders="/api/admin/email/delivery/feedback-providers";
function feedbackList(value:unknown):FeedbackProviders{
  const x=entry(value);
  const list=(value:unknown)=>{if(!Array.isArray(value)||value.length>20)throw new ApiFailure(0);return value.map(required);};
  return {providers:list(x.providers),addresses:list(x.addresses),bounceHost:shortText(x.bounceHost,253),
    version:quantity(x.version)};
}
export async function readFeedbackProviders():Promise<FeedbackProviders>{
  return feedbackList(await request(feedbackProviders,"GET"));
}
export async function saveFeedbackProviders(providers:string[],addresses:string[],expectedVersion:number):Promise<FeedbackProviders>{
  return feedbackList(await request(feedbackProviders,"POST",{providers,addresses,expectedVersion},await token()));
}

// Webhooks (003): where the organization's mail events are sent. A signing secret is read only when it is made.
export const webhookEventTypes = ["email.accepted","email.relayed","email.delivered","email.deferred","email.bounced",
  "email.failed","email.uncertain","email.complained"] as const;
export type WebhookEventType = typeof webhookEventTypes[number];
const webhookFailures = ["url","dns","address","connect","tls","timeout","response","status"] as const;
export type WebhookFailure = typeof webhookFailures[number];
const webhookStates = ["pending","active","disabled"] as const;
export const webhookDeliveryStates = ["pending","in_progress","succeeded","failed","cancelled"] as const;
export type WebhookDeliveryState = typeof webhookDeliveryStates[number];
export interface WebhookSettings {url:string;types:WebhookEventType[]|null;includeRecipient:boolean}
export interface Webhook extends WebhookSettings {
  id:string;state:typeof webhookStates[number];disabledReason:"administrator"|"gone"|"failing"|null;version:number;
  lastSuccessAt:string|null;lastFailureAt:string|null;lastFailure:WebhookFailure|null;lastStatus:number|null;
  previousSecretExpiresAt:string|null;waiting:number;testing:boolean;
}
export interface WebhookAttempt {number:number;at:string;statusCode:number|null;durationMs:number;failure:WebhookFailure|null}
export interface WebhookDelivery {
  id:string;eventId:string;type:WebhookEventType|"webhook.test";state:WebhookDeliveryState;attempts:number;replayed:boolean;createdAt:string;
  nextAttemptAt:string|null;history:WebhookAttempt[];
}
const webhooks="/api/admin/email/webhooks";
const webhookSecret=/^whsec_[A-Za-z0-9+/]{43}=$/;
const webhookPath=(id:string)=>{if(!nonemptyId(id))throw new ApiFailure(400);return webhooks+"/"+id;};
const status=(x:unknown):x is number|null=>x===null||whole(x)&&x>=100&&x<=999;
const oneFailure=(x:unknown):x is WebhookFailure|null=>x===null||webhookFailures.includes(x as WebhookFailure);
function webhook(value:unknown):Webhook{
  const x=(value??{}) as Partial<Webhook>;
  if(!nonemptyId(x.id)||typeof x.url!=="string"||!x.url.startsWith("https://")||x.url.length>2048||
    !(x.types===null||Array.isArray(x.types)&&x.types.every(t=>webhookEventTypes.includes(t)))||
    typeof x.includeRecipient!=="boolean"||!webhookStates.includes(x.state!)||
    x.disabledReason===undefined||!(x.disabledReason===null||["administrator","gone","failing"].includes(x.disabledReason))||!whole(x.version)||
    !instantOrNull(x.lastSuccessAt)||!instantOrNull(x.lastFailureAt)||!oneFailure(x.lastFailure)||!status(x.lastStatus)||
    !instantOrNull(x.previousSecretExpiresAt)||!whole(x.waiting)||typeof x.testing!=="boolean")throw new ApiFailure(0);
  return {id:x.id,url:x.url,types:x.types,includeRecipient:x.includeRecipient,state:x.state!,disabledReason:x.disabledReason,
    version:x.version,lastSuccessAt:x.lastSuccessAt,lastFailureAt:x.lastFailureAt,lastFailure:x.lastFailure,
    lastStatus:x.lastStatus,previousSecretExpiresAt:x.previousSecretExpiresAt,waiting:x.waiting,testing:x.testing};
}
function webhookDelivery(value:unknown):WebhookDelivery{
  const x=(value??{}) as Partial<WebhookDelivery>;
  if(!nonemptyId(x.id)||!/^evt_[0-9a-f]{32}$/.test(x.eventId??"")||!(x.type==="webhook.test"||webhookEventTypes.includes(x.type as WebhookEventType))||
    !webhookDeliveryStates.includes(x.state!)||!whole(x.attempts)||typeof x.replayed!=="boolean"||!validDate(x.createdAt)||
    !instantOrNull(x.nextAttemptAt)||!Array.isArray(x.history)||x.history.length>10)throw new ApiFailure(0);
  const history=x.history.map((a):WebhookAttempt=>{
    if(!a||!whole(a.number)||!validDate(a.at)||!status(a.statusCode)||!whole(a.durationMs)||!oneFailure(a.failure))
      throw new ApiFailure(0);
    return {number:a.number,at:a.at,statusCode:a.statusCode,durationMs:a.durationMs,failure:a.failure};
  });
  return {id:x.id,eventId:x.eventId!,type:x.type!,state:x.state!,attempts:x.attempts,replayed:x.replayed,createdAt:x.createdAt,
    nextAttemptAt:x.nextAttemptAt,history};
}
function newSecret(value:unknown):string{
  const secret=(value as {secret?:unknown}|null)?.secret;
  if(typeof secret!=="string"||!webhookSecret.test(secret))throw new ApiFailure(0);
  return secret;
}
export async function listWebhooks():Promise<Webhook[]>{
  const v=await request(webhooks,"GET");
  if(!Array.isArray(v)||v.length>5)throw new ApiFailure(0);
  return v.map(webhook);
}
export async function createWebhook(settings:WebhookSettings):Promise<string>{
  return newSecret(await request(webhooks,"POST",settings,await token()));
}
const webhookChange=async(id:string,action:string,body:object)=>
  request(webhookPath(id)+action,"POST",body,await token());
export async function updateWebhook(hook:Webhook,settings:WebhookSettings){
  await webhookChange(hook.id,"",{...settings,expectedVersion:hook.version});
}
export async function setWebhookEnabled(hook:Webhook,enabled:boolean){
  await webhookChange(hook.id,"/enabled",{enabled,expectedVersion:hook.version});
}
export async function deleteWebhook(hook:Webhook){await webhookChange(hook.id,"/delete",{expectedVersion:hook.version});}
export async function testWebhook(id:string){await webhookChange(id,"/test",{});}
export async function rotateWebhookSecret(hook:Webhook,overlapHours:number):Promise<string>{
  return newSecret(await webhookChange(hook.id,"/rotate-secret",{overlapHours,expectedVersion:hook.version}));
}
export async function listWebhookDeliveries(id:string,state?:WebhookDeliveryState,before?:string):
  Promise<{items:WebhookDelivery[];next:string|null}>{
  const query=new URLSearchParams({limit:"50",...(state?{state}:{}),...(before?{before}:{})});
  const x=await request(webhookPath(id)+"/deliveries?"+query,"GET") as {items?:unknown;next?:unknown}|null;
  if(!x||!Array.isArray(x.items)||x.items.length>50||!(x.next===null||nonemptyId(x.next)))throw new ApiFailure(0);
  return {items:x.items.map(webhookDelivery),next:x.next};
}
export async function redeliverWebhook(id:string,deliveryId:string){
  if(!nonemptyId(deliveryId))throw new ApiFailure(400);
  await webhookChange(id,"/deliveries/"+deliveryId+"/redeliver",{});
}
export async function replayWebhook(id:string,from:string,to:string):Promise<number>{
  const x=await webhookChange(id,"/replay",{from,to}) as {queued?:unknown}|null;
  if(!x||!whole(x.queued))throw new ApiFailure(0);
  return x.queued;
}

// The rules for files attached to messages (001). The ceilings come with them.
export type MalwareScan="off"|"required";
export interface AttachmentRules {malwareScan:MalwareScan;maxAttachmentsPerMessage:number;maxBytesPerAttachment:number;maxTotalBytesPerMessage:number}
export interface AttachmentPolicy extends AttachmentRules {version:number;ceilings:{maxAttachmentsPerMessage:number;maxBytesPerMessage:number};
  attachmentsConfigured:boolean;scannerConfigured:boolean}
const attachmentPolicy="/api/admin/email/attachment-policy";
export async function readAttachmentPolicy():Promise<AttachmentPolicy>{
  const x=entry(await request(attachmentPolicy,"GET")),ceilings=entry(x.ceilings);
  if(x.malwareScan!=="off"&&x.malwareScan!=="required"||typeof x.attachmentsConfigured!=="boolean"||typeof x.scannerConfigured!=="boolean")
    throw new ApiFailure(0);
  return {malwareScan:x.malwareScan,maxAttachmentsPerMessage:quantity(x.maxAttachmentsPerMessage),
    maxBytesPerAttachment:quantity(x.maxBytesPerAttachment),maxTotalBytesPerMessage:quantity(x.maxTotalBytesPerMessage),
    version:quantity(x.version),ceilings:{maxAttachmentsPerMessage:quantity(ceilings.maxAttachmentsPerMessage),
      maxBytesPerMessage:quantity(ceilings.maxBytesPerMessage)},
    attachmentsConfigured:x.attachmentsConfigured,scannerConfigured:x.scannerConfigured};
}
export async function saveAttachmentPolicy(rules:AttachmentRules,expectedVersion:number){
  await request(attachmentPolicy,"POST",{...rules,expectedVersion},await token());
}
