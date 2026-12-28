import React, { useEffect, useRef, useState } from "react";
import { ScrollView, useColorScheme } from "react-native";
import { Paragraph, TamaguiProvider, Theme, YStack, createTamagui } from "tamagui";
import { defaultConfig } from "@tamagui/config/v4";
import * as api from "./api";
import { Section, sectionsFor } from "./PortalNavigation";
import { EntryShell, PortalShell } from "./AppShell";
import { Action, Actions, Card, DarkContext, Muted, Subtitle, palette } from "./ui";
import { AuditPanel } from "./AuditPanel";
import { AccountPanel } from "./AccountPanel";
import { RecoveryCodes, SecondFactorSetup } from "./MfaPanels";
import { AdminField } from "./AdminField";
import { MembershipPanel } from "./MembershipPanel";
import { OrganizationPanel } from "./OrganizationPanel";
import { DomainPanel } from "./DomainPanel";
import { DnsConnectionPanel } from "./DnsConnectionPanel";
import { DnsZoneGrantPanel } from "./DnsZoneGrantPanel";
import { SenderPanel } from "./SenderPanel";
import { GroupPanel } from "./GroupPanel";
import { SuppressionPanel } from "./SuppressionPanel";
import { MailDomainPanel } from "./MailDomainPanel";
import { MailboxPanel } from "./MailboxPanel";
import { AliasPanel } from "./AliasPanel";
import { MailUserPanel } from "./MailUserPanel";
import { MailSettingsPanel } from "./MailSettingsPanel";
import { KeyPanel } from "./KeyPanel";
import { DeliveryPanel } from "./DeliveryPanel";
import { MessagesPanel } from "./MessagesPanel";
import { TemplatePanel } from "./TemplatePanel";
import { DeliveryPlatformPanel } from "./DeliveryPlatformPanel";
import { Language, TextKey, translate } from "./i18n";
import { errorKey } from "./errors";
import { CopyField } from "./CopyField";
import { GettingStartedPanel } from "./GettingStartedPanel";
import { UserPage } from "./UserPage";
import { EntraSignIn, readEntraReturn } from "./EntraSignIn";
import { SubscriptionPanel } from "./SubscriptionPanel";
import { MarketplacePanel } from "./MarketplacePanel";
import { ServiceContext, ServiceSelector } from "./services";
import { ServicePanel } from "./ServicePanel";
import { SendingPanel } from "./SendingPanel";
import { AttachmentPolicyPanel } from "./AttachmentPolicyPanel";
import { SendingPlatformPanel } from "./SendingPlatformPanel";
import { WebhookPanel } from "./WebhookPanel";

const config = createTamagui(defaultConfig);
/** Sections whose items belong to a service. */
const serviceSections: Section[] = ["domains","senders","groups","keys","templates","messages","mailDomains","mailboxes","aliases"];

export default function App() {
  // The page of mail users is published apart from the administration and shares nothing with it.
  const userPage = typeof window !== "undefined" && window.location?.pathname === "/user";
  return userPage ? <UserPage config={config}/> : <Portal/>;
}

function Portal() {
  const systemTheme = useColorScheme();
  const [theme, setTheme] = useState<"light" | "dark">(systemTheme === "dark" ? "dark" : "light");
  const [language, setLanguage] = useState<Language>("en");
  const [session, setSession] = useState<api.Session | null>(null);
  const [section, setSection] = useState<Section>("overview");
  const [loaded, setLoaded] = useState(false);
  const [busy, setBusy] = useState(false);
  const running = useRef(false);
  const refreshPending = useRef(false);
  const logoutPendingRef = useRef(false);
  const [logoutPending, setLogoutPending] = useState(false);
  const [error, setError] = useState<TextKey | null>(null);
  const [notice, setNotice] = useState<TextKey | null>(null);
  const [username, setUsername] = useState("");
  const [tenant, setTenant] = useState("");
  const [password, setPassword] = useState("");
  const [oldPassword, setOldPassword] = useState("");
  const [newPassword, setNewPassword] = useState("");
  const [confirmation, setConfirmation] = useState("");
  // Held in memory only, between the password and the code, and only while the page is visible.
  const [pending, setPending] = useState<{ username: string; tenant: string; password: string } | null>(null);
  const [code, setCode] = useState("");
  const [recovery, setRecovery] = useState<string[] | null>(null);
  // Read once, then taken out of the address so that a reload or a bookmark does not repeat it.
  const [entraReturn, setEntraReturn] = useState<string | null>(readEntraReturn);
  useEffect(() => {
    if (typeof window !== "undefined" && readEntraReturn() !== null) window.history.replaceState(null, "", window.location.pathname);
  }, []);
  const t = (key: TextKey) => translate(language, key);
  const dark = theme === "dark";

  function clearPasswords() {
    setPassword(""); setOldPassword(""); setNewPassword(""); setConfirmation(""); setCode("");
  }
  async function perform(action: () => Promise<void>, authenticated = false) {
    if (running.current) return;
    running.current = true;
    setBusy(true); setError(null); setNotice(null);
    try { await action(); }
    catch (failure) {
      const status = failure instanceof api.ApiFailure ? failure.status : 0;
      if (authenticated && status === 401) setSession(null);
      setError(errorKey(failure));
    } finally {
      clearPasswords(); running.current = false; setBusy(false);
      if(refreshPending.current && !logoutPendingRef.current) { refreshPending.current=false; void refresh(); }
    }
  }
  async function refresh() {
    if(logoutPendingRef.current) return;
    if(running.current) { refreshPending.current=true; return; }
    await perform(async () => {
      setSession(null); setLoaded(false); setSection("overview");
      setSession(await api.currentSession()); setLoaded(true);
    });
  }
  useEffect(() => {
    void refresh();
    if(typeof document==="undefined" || typeof window==="undefined") return;
    const onVisibility=()=>{
      if(document.visibilityState==="hidden") { clearPasswords(); setPending(null); setRecovery(null); setLoaded(false); }
      else if(document.visibilityState==="visible" && !logoutPendingRef.current) void refresh();
    };
    const onPageShow=(event:PageTransitionEvent)=>{if(event.persisted && !logoutPendingRef.current) void refresh();};
    document.addEventListener("visibilitychange",onVisibility);
    window.addEventListener("pageshow",onPageShow);
    return ()=>{document.removeEventListener("visibilitychange",onVisibility);window.removeEventListener("pageshow",onPageShow);};
  }, []);
  useEffect(() => { setSection("overview"); }, [session?.id, session?.tenantId, session?.isPlatformAdministrator, session?.mustChangePassword]);
  // Sections that exist only where the marketplace or webhooks are on.
  const features = { subscription: session?.marketplace?.subscription === true,
    marketplace: session?.isPlatformAdministrator === true && session.marketplace !== undefined,
    webhooks: session?.webhooks === true };
  const activeSection = session && sectionsFor(session.isPlatformAdministrator, features).includes(section) ? section : "overview";
  const navigate = (next:Section) => { if(running.current || !session || !sectionsFor(session.isPlatformAdministrator, features).includes(next)) return; setSection(next); setError(null); setNotice(null); };
  const visible = () => typeof document === "undefined" || document.visibilityState === "visible";
  const attempt = (step: { username: string; tenant: string; password: string }, factor?: string) => {
    void perform(async () => {
      try {
        setSession(await api.login(step.username, step.password, step.tenant, factor));
        setPending(null); setUsername(""); setTenant("");
      } catch (failure) {
        const refusal = failure instanceof api.ApiFailure ? failure.code : undefined;
        if (refusal === "mfa_required") { if (visible()) setPending(step); return; }
        if (refusal === "invalid_credentials") setPending(null);
        throw failure;
      }
    });
  };
  const signIn = () => {
    const step = { username: username.trim(), tenant: tenant.trim(), password };
    clearPasswords();
    attempt(step);
  };
  const verifyCode = () => {
    const factor = code.trim();
    if (!pending || !factor) return;
    setCode("");
    attempt(pending, factor);
  };
  const cancelCode = () => { setPending(null); clearPasswords(); setError(null); };
  // Confirming a second factor ends the session, so the codes are shown signed out.
  const factorConfirmed = (codes: string[]) => { setSession(null); if (visible()) setRecovery(codes); };
  const replacePassword = () => {
    if (newPassword.length < 15 || newPassword !== confirmation || newPassword === oldPassword) {
      setError("mismatch"); clearPasswords(); return;
    }
    const old = oldPassword, next = newPassword;
    clearPasswords();
    void perform(async () => {
      await api.changePassword(old, next);
      setSession(null); setNotice("changed");
    }, true);
  };
  const signOut = () => {
    if(running.current) return;
    logoutPendingRef.current=true; setLogoutPending(true); refreshPending.current=false;
    setSession(null); setSection("overview"); clearPasswords(); setPending(null); setRecovery(null);
    void perform(async () => {
      try { await api.logout(); }
      catch(failure) { if(!(failure instanceof api.ApiFailure && failure.status===401)) throw failure; }
      logoutPendingRef.current=false; setLogoutPending(false); setLoaded(true);
    });
  };

  const colors = palette(dark);
  const preferences = { language, onLanguage: () => setLanguage(language === "en" ? "it" : "en"), onTheme: () => setTheme(dark ? "light" : "dark") };
  const open = !logoutPending && !recovery && loaded && session && !session.mustChangePassword && !session.mfaEnrollmentRequired ? session : null;
  const noticeText = notice && <Paragraph accessibilityRole="alert">{t(notice)}</Paragraph>;
  // Read without holding the page: with one service, and where it cannot be read, nothing changes.
  const [services, setServices] = useState<api.Service[]>([]);
  const [service, setService] = useState("");
  const organization = open?.tenantId;
  const current = useRef(organization);
  current.current = organization;
  const loadServices = async () => {
    const asked = current.current;
    const found = await api.listServices();
    if (current.current === asked) setServices(found);
  };
  // A pause of sending is said on every page; where it cannot be read, the section of the limits still says it.
  const [sendingPaused, setSendingPaused] = useState(false);
  useEffect(() => {
    setServices([]); setService(""); setSendingPaused(false);
    if (!organization) return;
    void loadServices().catch(() => {});
    void api.readSending().then(found => { if (current.current === organization) setSendingPaused(found.paused !== null); }).catch(() => {});
  }, [organization]);
  // A section of a service starts again when the choice changes.
  const scoped = serviceSections.includes(activeSection);
  const of = (name: string) => name + open?.tenantId + (service && "-" + service);
  const scroll = useRef<ScrollView>(null);
  useEffect(() => { scroll.current?.scrollTo({ y: 0, animated: false }); }, [activeSection]);

  return <TamaguiProvider config={config} defaultTheme={theme}>
    <Theme name={theme}>
      <DarkContext.Provider value={dark}>
      <YStack flex={1} backgroundColor={colors.page as never}>
        {/* Outside the scroll area, so it stays in view above whichever action was refused. */}
        {error && <YStack paddingHorizontal={20} paddingVertical="$2" backgroundColor={colors.surface as never} borderBottomWidth={2} borderColor={colors.bad as never}>
          <Paragraph accessibilityRole="alert" width="100%" maxWidth={1024} alignSelf="center" fontWeight="600" color={colors.bad as never}>{t(error)}</Paragraph>
        </YStack>}
        <ScrollView ref={scroll} contentContainerStyle={{ flexGrow: 1 }}>
          {open ? <ServiceContext.Provider value={{ list: services, selected: service, select: setService, reload: loadServices }}>
            <PortalShell {...preferences} account={{ username: open.username, platform: open.isPlatformAdministrator, features }} section={activeSection}
              onSelect={navigate} busy={busy} onRefresh={() => void refresh()} onSignOut={signOut}>
            {noticeText}
            {sendingPaused&&<Card borderColor={colors.bad as never} gap="$2">
              <Paragraph fontWeight="700" color={colors.bad as never}>{t("sendPausedBanner")}</Paragraph>
              {activeSection!=="sending"&&<Action disabled={busy} onPress={()=>navigate("sending")}>{t("sendSeeWhy")}</Action>}
            </Card>}
            {scoped&&<ServiceSelector language={language} busy={busy}/>}
            {activeSection==="overview"&&<YStack gap="$3">
              <GettingStartedPanel key={"start-"+open.id} language={language} busy={busy} onSelect={navigate} onSignedOut={()=>{setSession(null);setError("sessionEnded");}}/>
              <CopyField language={language} label={t("currentTenantId")} value={open.tenantId}/></YStack>}
            {open.isPlatformAdministrator && activeSection==="organizations" && <OrganizationPanel key={"platform-"+open.id} session={open} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="subscription"&&<SubscriptionPanel key={"subscription-"+open.tenantId} language={language} busy={busy} perform={perform}/>}
            {activeSection==="marketplace"&&<MarketplacePanel key={"marketplace-"+open.id} language={language} busy={busy} perform={perform}/>}
            {activeSection==="membership"&&<MembershipPanel key={"membership-"+open.id} session={open} language={language} dark={dark} busy={busy} perform={perform} onSelfDisabled={()=>setSession(null)}/>}
            {activeSection==="services"&&<ServicePanel key={"services-"+open.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="domains"&&<DomainPanel key={of("domains-")} language={language} dark={dark} busy={busy} perform={perform} onSelect={navigate}/>}
            {activeSection==="dnsConnections"&&<DnsConnectionPanel key={"dns-connections-"+open.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="senders"&&<SenderPanel key={of("senders-")} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="groups"&&<GroupPanel key={of("groups-")} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="keys"&&<KeyPanel key={of("keys-")} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="templates"&&<TemplatePanel key={of("templates-")} language={language} dark={dark} busy={busy} perform={perform} platform={open.isPlatformAdministrator} onSelect={navigate} onSignedOut={()=>{setSession(null);setError("sessionEnded");}}/>}
            {activeSection==="attachments"&&<AttachmentPolicyPanel key={"attachments-"+open.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="suppressions"&&<SuppressionPanel key={"suppressions-"+open.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="mailDomains"&&<MailDomainPanel key={of("mail-domains-")} language={language} dark={dark} busy={busy} perform={perform} onSelect={navigate}/>}
            {activeSection==="mailboxes"&&<MailboxPanel key={of("mailboxes-")} language={language} dark={dark} busy={busy} perform={perform} onSelect={navigate}/>}
            {activeSection==="aliases"&&<AliasPanel key={of("aliases-")} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="mailUsers"&&<MailUserPanel key={"mail-users-"+open.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="mailSettings"&&<MailSettingsPanel key={"mail-settings-"+open.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="delivery"&&<DeliveryPanel key={"delivery-"+open.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="sending"&&<SendingPanel key={"sending-"+open.tenantId} language={language} busy={busy} perform={perform} onPaused={setSendingPaused}/>}
            {open.isPlatformAdministrator && activeSection==="sendingPlatform" && <SendingPlatformPanel key={"sending-platform-"+open.id} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="messages"&&<MessagesPanel key={of("messages-")} language={language} dark={dark} busy={busy} perform={perform} platform={open.isPlatformAdministrator} onSelect={navigate} onSignedOut={()=>{setSession(null);setError("sessionEnded");}}/>}
            {activeSection==="webhooks"&&<WebhookPanel key={"webhooks-"+open.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}
            {open.isPlatformAdministrator && activeSection==="deliveryPlatform" && <DeliveryPlatformPanel key={"delivery-platform-"+open.id} language={language} dark={dark} busy={busy} perform={perform}/>}
            {open.isPlatformAdministrator && activeSection==="dnsZones" && <DnsZoneGrantPanel key={"dns-zones-"+open.id} language={language} dark={dark} busy={busy} perform={perform}/>}
            {activeSection==="audit"&&<AuditPanel key={"audit-"+open.id} session={open} language={language} busy={busy} perform={perform}/>}
            {activeSection==="account"&&<AccountPanel key={"account-"+open.id} external={open.provider==="entra"} language={language} dark={dark} busy={busy} perform={perform} onChanged={()=>{setSession(null);setNotice("changed");}} onFactorConfirmed={factorConfirmed}/>}
          </PortalShell></ServiceContext.Provider> : <EntryShell {...preferences}>
            {noticeText}
            {logoutPending ? <>
              <Paragraph accessibilityRole="alert">{t("logoutUnconfirmed")}</Paragraph>
              <Action kind="primary" disabled={busy} onPress={signOut}>{t("retryLogout")}</Action>
            </> : recovery ? <RecoveryCodes language={language} codes={recovery} onSaved={()=>{setRecovery(null);setNotice("mfaEnabled");}}/>
            : !loaded ? <>
              <Paragraph>{t("checking")}</Paragraph>
              {!busy && <Action onPress={() => void refresh()}>{t("retry")}</Action>}
            </> : !session ? pending ? <>
              <Subtitle>{t("secondFactorTitle")}</Subtitle>
              <Muted>{t("mfaCodeHelp")}</Muted>
              <AdminField label={t("mfaCodeLabel")} value={code} onChange={setCode} dark={dark} busy={busy} maxLength={40} onSubmit={verifyCode}/>
              <Actions>
                <Action kind="primary" disabled={busy || !code.trim()} onPress={verifyCode}>{t("verifyCode")}</Action>
                <Action disabled={busy} onPress={cancelCode}>{t("cancel")}</Action>
              </Actions>
            </> : <EntraSignIn language={language} dark={dark} busy={busy} perform={perform} outcome={entraReturn}
                onDone={() => setEntraReturn(null)} onSignedIn={() => void refresh()}>
              <Subtitle>{t("signIn")}</Subtitle>
              <AdminField label={t("username")} value={username} onChange={setUsername} dark={dark} busy={false} maxLength={254}/>
              <AdminField label={t("tenant")} value={tenant} onChange={setTenant} dark={dark} busy={false} maxLength={254}/>
              <Muted>{t("tenantHelp")}</Muted>
              <AdminField label={t("password")} value={password} onChange={setPassword} secret dark={dark} busy={false} maxLength={128}/>
              <Action kind="primary" disabled={busy || !username.trim() || !password} onPress={signIn}>{t("signIn")}</Action>
            </EntraSignIn> : session.mustChangePassword ? <>
              <Subtitle>{t("changeTitle")}</Subtitle>
              <Muted>{t("changeHelp")}</Muted>
              <AdminField label={t("oldPassword")} value={oldPassword} onChange={setOldPassword} secret dark={dark} busy={false} maxLength={128}/>
              <AdminField label={t("newPassword")} value={newPassword} onChange={setNewPassword} secret dark={dark} busy={false} maxLength={128}/>
              <AdminField label={t("confirmPassword")} value={confirmation} onChange={setConfirmation} secret dark={dark} busy={false} maxLength={128}/>
              <Actions>
                <Action kind="primary" disabled={busy || !oldPassword || !newPassword || !confirmation} onPress={replacePassword}>{t("change")}</Action>
                <Action disabled={busy} onPress={signOut}>{t("signOut")}</Action>
              </Actions>
            </> : <>
              <Subtitle>{t("enrolTitle")}</Subtitle>
              <Muted>{t("enrolHelp")}</Muted>
              <SecondFactorSetup key={session.id} language={language} dark={dark} busy={busy} perform={perform} onConfirmed={factorConfirmed}/>
              <Action disabled={busy} onPress={signOut}>{t("signOut")}</Action>
            </>}
          </EntryShell>}
        </ScrollView>
      </YStack>
      </DarkContext.Provider>
    </Theme>
  </TamaguiProvider>;
}
