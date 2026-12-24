import React, { useEffect, useRef, useState } from "react";
import { ScrollView, TextInput, useColorScheme } from "react-native";
import { Button, H2, Paragraph, TamaguiProvider, Theme, XStack, YStack, createTamagui } from "tamagui";
import { defaultConfig } from "@tamagui/config/v4";
import * as api from "./api";
import { PortalNavigation, Section, sectionsFor } from "./PortalNavigation";
import { AuditPanel } from "./AuditPanel";
import { AccountPanel } from "./AccountPanel";
import { RecoveryCodes, SecondFactorSetup } from "./MfaPanels";
import { AdminField } from "./AdminField";
import { MembershipPanel } from "./MembershipPanel";
import { OrganizationPanel } from "./OrganizationPanel";
import { DomainPanel } from "./DomainPanel";
import { SenderPanel } from "./SenderPanel";
import { GroupPanel } from "./GroupPanel";
import { SuppressionPanel } from "./SuppressionPanel";
import { KeyPanel } from "./KeyPanel";
import { DeliveryPanel } from "./DeliveryPanel";
import { DeliveryPlatformPanel } from "./DeliveryPlatformPanel";
import { Language, TextKey, translate } from "./i18n";
import { errorKey } from "./errors";
import { CopyField } from "./CopyField";
import { GettingStartedPanel } from "./GettingStartedPanel";

const config = createTamagui(defaultConfig);

type FieldProps = { label: string; value: string; onChange: (value: string) => void; secret?: boolean; dark: boolean };
function Field({ label, value, onChange, secret, dark }: FieldProps) {
  return <YStack gap="$2">
    <Paragraph fontWeight="600">{label}</Paragraph>
    <TextInput accessibilityLabel={label} value={value} onChangeText={onChange}
      secureTextEntry={secret} autoCapitalize="none" autoCorrect={false} autoComplete="off"
      maxLength={secret ? 128 : 254}
      style={{ minHeight: 46, padding: 12, borderWidth: 1, borderRadius: 8,
        borderColor: dark ? "#64748b" : "#94a3b8", color: dark ? "#f8fafc" : "#172033",
        backgroundColor: dark ? "#162031" : "#ffffff" }} />
  </YStack>;
}
export default function App() {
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
  const activeSection = session && sectionsFor(session.isPlatformAdministrator).includes(section) ? section : "overview";
  const navigate = (next:Section) => { if(running.current || !session || !sectionsFor(session.isPlatformAdministrator).includes(next)) return; setSection(next); setError(null); setNotice(null); };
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

  return <TamaguiProvider config={config} defaultTheme={theme}>
    <Theme name={theme}>
      <YStack flex={1} backgroundColor="$background">
        {/* Outside the scroll area, so it stays in view above whichever action was refused. */}
        {error && <YStack paddingHorizontal={20} paddingTop="$3">
          <Paragraph accessibilityRole="alert" width="100%" maxWidth={1024} alignSelf="center" color={dark ? "#fca5a5" : "#991b1b"}>{t(error)}</Paragraph>
        </YStack>}
        <ScrollView contentContainerStyle={{ flexGrow: 1, padding: 20 }}>
          <YStack width="100%" maxWidth={session && !session.mustChangePassword && !session.mfaEnrollmentRequired ? 1024 : 640} alignSelf="center" gap="$5" paddingVertical="$5">
            <XStack justifyContent="space-between" alignItems="center" flexWrap="wrap" gap="$2">
              <YStack gap="$1" flexShrink={1} maxWidth="100%">
                <H2 size="$7">{t("title")}</H2>
                <Paragraph>{t("subtitle")}</Paragraph>
              </YStack>
              <XStack gap="$2">
                <Button size="$3" onPress={() => setLanguage(language === "en" ? "it" : "en")}>{t("language")}</Button>
                <Button size="$3" onPress={() => setTheme(dark ? "light" : "dark")}>{t("theme")}</Button>
              </XStack>
            </XStack>
            <YStack borderWidth={1} borderColor="$borderColor" borderRadius="$5" padding="$5" gap="$4">
              {notice && <Paragraph accessibilityRole="alert">{t(notice)}</Paragraph>}
              {logoutPending ? <>
                <Paragraph accessibilityRole="alert">{t("logoutUnconfirmed")}</Paragraph>
                <Button disabled={busy} onPress={signOut}>{t("retryLogout")}</Button>
              </> : recovery ? <RecoveryCodes language={language} codes={recovery} onSaved={()=>{setRecovery(null);setNotice("mfaEnabled");}}/>
              : !loaded ? <>
                <Paragraph>{t("checking")}</Paragraph>
                {!busy && <Button onPress={() => void refresh()}>{t("retry")}</Button>}
              </> : !session ? pending ? <>
                <H2 size="$6">{t("secondFactorTitle")}</H2>
                <Paragraph>{t("mfaCodeHelp")}</Paragraph>
                <AdminField label={t("mfaCodeLabel")} value={code} onChange={setCode} dark={dark} busy={busy} maxLength={40} onSubmit={verifyCode}/>
                <Button disabled={busy || !code.trim()} onPress={verifyCode}>{t("verifyCode")}</Button>
                <Button disabled={busy} onPress={cancelCode}>{t("cancel")}</Button>
              </> : <>
                <H2 size="$6">{t("signIn")}</H2>
                <Field label={t("username")} value={username} onChange={setUsername} dark={dark} />
                <Field label={t("tenant")} value={tenant} onChange={setTenant} dark={dark} />
                <Paragraph size="$2">{t("tenantHelp")}</Paragraph>
                <Field label={t("password")} value={password} onChange={setPassword} secret dark={dark} />
                <Button disabled={busy || !username.trim() || !password} onPress={signIn}>{t("signIn")}</Button>
              </> : session.mustChangePassword ? <>
                <H2 size="$6">{t("changeTitle")}</H2>
                <Paragraph>{t("changeHelp")}</Paragraph>
                <Field label={t("oldPassword")} value={oldPassword} onChange={setOldPassword} secret dark={dark} />
                <Field label={t("newPassword")} value={newPassword} onChange={setNewPassword} secret dark={dark} />
                <Field label={t("confirmPassword")} value={confirmation} onChange={setConfirmation} secret dark={dark} />
                <Button disabled={busy || !oldPassword || !newPassword || !confirmation} onPress={replacePassword}>{t("change")}</Button>
                <Button disabled={busy} onPress={signOut}>{t("signOut")}</Button>
              </> : session.mfaEnrollmentRequired ? <>
                <H2 size="$6">{t("enrolTitle")}</H2>
                <Paragraph>{t("enrolHelp")}</Paragraph>
                <SecondFactorSetup key={session.id} language={language} dark={dark} busy={busy} perform={perform} onConfirmed={factorConfirmed}/>
                <Button disabled={busy} onPress={signOut}>{t("signOut")}</Button>
              </> : <>
                <H2 size="$6">{t("dashboard")}</H2>
                <Paragraph>{t("signedIn")} {session.username}</Paragraph>
                <Paragraph fontWeight="600">{t(session.isPlatformAdministrator ? "platform" : "member")}</Paragraph>
                <Paragraph>{t("ready")}</Paragraph>
                <Button disabled={busy} onPress={()=>void refresh()}>{t("refreshSession")}</Button>
                <PortalNavigation platform={session.isPlatformAdministrator} section={activeSection} onSelect={navigate} language={language} busy={busy}/>
                {activeSection==="overview"&&<YStack gap="$2"><Paragraph>{t("overviewHelp")}</Paragraph><CopyField language={language} label={t("currentTenantId")} value={session.tenantId}/>
                  <GettingStartedPanel key={"start-"+session.id} language={language} dark={dark} busy={busy} onSelect={navigate} onSignedOut={()=>{setSession(null);setError("sessionEnded");}}/></YStack>}
                {session.isPlatformAdministrator && activeSection==="organizations" && <OrganizationPanel key={"platform-"+session.id} session={session} language={language} dark={dark} busy={busy} perform={perform}/>}
                {activeSection==="membership"&&<MembershipPanel key={"membership-"+session.id} session={session} language={language} dark={dark} busy={busy} perform={perform} onSelfDisabled={()=>setSession(null)}/>}{activeSection==="domains"&&<DomainPanel key={"domains-"+session.tenantId} language={language} dark={dark} busy={busy} perform={perform} onSelect={navigate}/>}{activeSection==="senders"&&<SenderPanel key={"senders-"+session.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}{activeSection==="groups"&&<GroupPanel key={"groups-"+session.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}{activeSection==="keys"&&<KeyPanel key={"keys-"+session.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}{activeSection==="suppressions"&&<SuppressionPanel key={"suppressions-"+session.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}
                {activeSection==="delivery"&&<DeliveryPanel key={"delivery-"+session.tenantId} language={language} dark={dark} busy={busy} perform={perform}/>}
                {session.isPlatformAdministrator && activeSection==="deliveryPlatform" && <DeliveryPlatformPanel key={"delivery-platform-"+session.id} language={language} dark={dark} busy={busy} perform={perform}/>}
                {activeSection==="audit"&&<AuditPanel key={"audit-"+session.id} session={session} language={language} busy={busy} perform={perform}/>}
                {activeSection==="account"&&<AccountPanel key={"account-"+session.id} language={language} dark={dark} busy={busy} perform={perform} onChanged={()=>{setSession(null);setNotice("changed");}} onFactorConfirmed={factorConfirmed}/>}
                <Button disabled={busy} onPress={signOut}>{t("signOut")}</Button>
              </>}
            </YStack>
          </YStack>
        </ScrollView>
      </YStack>
    </Theme>
  </TamaguiProvider>;
}
