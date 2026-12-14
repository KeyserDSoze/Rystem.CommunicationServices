import i18next from "i18next";

export type Language = "en" | "it";
const en = {
  title: "Communication Services", subtitle: "Administration portal", signIn: "Sign in",
  username: "Username", password: "Password", tenant: "Organization ID (optional)",
  tenantHelp: "Leave empty for the platform administrator.",
  changeTitle: "Change your password", changeHelp: "You must replace your initial password before continuing.",
  oldPassword: "Current password", newPassword: "New password", confirmPassword: "Confirm new password",
  change: "Change password", changed: "Password changed. Sign in again.",
  mismatch: "Choose a new password of at least 15 characters and confirm it.",
  dashboard: "Overview", signedIn: "Signed in as", platform: "Platform administrator",
  member: "Organization administrator", signOut: "Sign out", checking: "Checking session…",
  invalid: "The request was not accepted. Check the information entered.",
  throttled: "Too many attempts. Try again later.", unavailable: "Service unavailable. Try again.",
  forbidden: "You do not have permission for this action.", retry: "Retry",
  theme: "Switch theme", language: "Italiano", ready: "Your session is active.",
  foundation: "Domain, sender and API key management will be added to this console.",
  apiKeys:"API keys",loadKeys:"Load API keys",noKeys:"No API keys.",revoked:"Revoked",expired:"Expired",activeKey:"Active",expires:"Expires",revoke:"Revoke key",revokeWarning:"Revocation permanently disables this credential.",confirmRevoke:"Confirm revocation",cancel:"Cancel",
  senders:"Senders",loadSenders:"Load senders",selectDomain:"Select a verified domain",senderAddress:"Sender address",createSender:"Create sender",noSenders:"No senders registered.",nextPage:"Next page",
  domains:"Domains",loadDomains:"Load domains",domainName:"Domain name",registerDomain:"Register domain",noDomains:"No domains registered.",verified:"Verified",notVerified:"Not verified",enabled:"Enabled",disabled:"Disabled",txtHelp:"Publish this exact TXT record in DNS.",verifyDomain:"Verify DNS",disable:"Disable",enable:"Enable",
};
const it: typeof en = {
  title: "Communication Services", subtitle: "Portale amministrativo", signIn: "Accedi",
  username: "Nome utente", password: "Password", tenant: "ID organizzazione (facoltativo)",
  tenantHelp: "Lascia vuoto per l'amministratore di piattaforma.",
  changeTitle: "Cambia la password", changeHelp: "Devi sostituire la password iniziale prima di continuare.",
  oldPassword: "Password attuale", newPassword: "Nuova password", confirmPassword: "Conferma nuova password",
  change: "Cambia password", changed: "Password cambiata. Accedi di nuovo.",
  mismatch: "Scegli una nuova password di almeno 15 caratteri e confermala.",
  dashboard: "Panoramica", signedIn: "Accesso effettuato come", platform: "Amministratore di piattaforma",
  member: "Amministratore di organizzazione", signOut: "Esci", checking: "Verifica sessione…",
  invalid: "Richiesta non accettata. Controlla i dati inseriti.",
  throttled: "Troppi tentativi. Riprova più tardi.", unavailable: "Servizio non disponibile. Riprova.",
  forbidden: "Non hai il permesso per questa azione.", retry: "Riprova",
  theme: "Cambia tema", language: "English", ready: "La sessione è attiva.",
  foundation: "La gestione di domini, mittenti e chiavi API sarà aggiunta a questa console.",
  apiKeys:"Chiavi API",loadKeys:"Carica chiavi API",noKeys:"Nessuna chiave API.",revoked:"Revocata",expired:"Scaduta",activeKey:"Attiva",expires:"Scadenza",revoke:"Revoca chiave",revokeWarning:"La revoca disabilita definitivamente questa credenziale.",confirmRevoke:"Conferma revoca",cancel:"Annulla",
  senders:"Mittenti",loadSenders:"Carica mittenti",selectDomain:"Seleziona un dominio verificato",senderAddress:"Indirizzo mittente",createSender:"Crea mittente",noSenders:"Nessun mittente registrato.",nextPage:"Pagina successiva",
  domains:"Domini",loadDomains:"Carica domini",domainName:"Nome dominio",registerDomain:"Registra dominio",noDomains:"Nessun dominio registrato.",verified:"Verificato",notVerified:"Non verificato",enabled:"Attivo",disabled:"Disattivato",txtHelp:"Pubblica questo record TXT esatto nel DNS.",verifyDomain:"Verifica DNS",disable:"Disattiva",enable:"Attiva",
};
export type TextKey = keyof typeof en;
const instance = i18next.createInstance();
void instance.init({ lng: "en", fallbackLng: "en", initAsync: false,
  resources: { en: { translation: en }, it: { translation: it } },
  interpolation: { escapeValue: false } });
export const translate = (language: Language, key: TextKey): string => instance.getFixedT(language)(key);
