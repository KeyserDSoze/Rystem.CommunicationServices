import i18next from "i18next";

export type Language = "en" | "it";
const en = {
  suppressions:"Recipient suppressions",loadSuppressions:"Load suppressions and hold",suppressAddress:"Recipient address",addSuppression:"Suppress recipient",noSuppressions:"No suppressions on this page.",manualSuppression:"Manual exclusion",hardBounceSuppression:"Hard bounce exclusion",protectedSuppression:"Protected from manual release.",releaseSuppression:"Review manual release",releaseWarning:"Verify the basis for release. This does not requeue mail or release a tenant hold.",confirmedError:"Confirmed error",confirmedReconsent:"Confirmed renewed consent",confirmRelease:"Confirm manual release",holdStatus:"Bounce hold",held:"Held",notHeld:"Not held",holdRemaining:"Evidence remaining",completeEvidence:"Evidence complete",incompleteEvidence:"Evidence incomplete: cannot clear the hold through reconciliation.",reconcileHold:"Review reconciliation",reconcileWarning:"Move up to 100 evidence entries into permanent hard-bounce suppression. The server alone determines whether the hold can clear.",confirmReconcile:"Confirm reconciliation",
  newKey:"New API key",keyName:"Key name",keyLifetime:"Lifetime (days, 1–365)",grantHelp:"Select explicit email.send grants. Group membership may change; the server checks authorization.",selectedGrants:"Selected grants",removeGrant:"Remove grant",senderGrant:"Sender",groupGrant:"Group",issueKey:"Issue key",rotateKey:"Rotate key",confirmRotate:"Confirm rotation",rotateWarning:"Rotation revokes the old credential immediately and preserves its grants.",secretWarning:"Save this credential securely now. It cannot be retrieved again. It disappears when you dismiss it, leave the page or after two minutes.",dismissSecret:"Hide credential permanently",replacement:"Replacement ID",uncertainKey:"The issuance or rotation may have succeeded. Reload and inspect the key list before attempting another operation.",reviewedKeys:"I have reviewed the key list",
  groups:"Sender groups",loadGroups:"Load sender groups",groupName:"Group name",createGroup:"Create group",groupSenderHelp:"Select an enabled sender to add to a group.",groupMembers:"Members",addMember:"Add selected sender",removeMember:"Remove member",noGroups:"No sender groups.",nextSenders:"Next sender page",nextGroups:"Next group page",conflict:"The state changed or the operation is not allowed. Reload before trying again.",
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
  suppressions:"Esclusioni destinatari",loadSuppressions:"Carica esclusioni e blocco",suppressAddress:"Indirizzo destinatario",addSuppression:"Escludi destinatario",noSuppressions:"Nessuna esclusione in questa pagina.",manualSuppression:"Esclusione manuale",hardBounceSuppression:"Esclusione per hard bounce",protectedSuppression:"Protetta dal rilascio manuale.",releaseSuppression:"Valuta rilascio manuale",releaseWarning:"Verifica il motivo del rilascio. Non reinserisce messaggi in coda né sblocca il tenant.",confirmedError:"Errore confermato",confirmedReconsent:"Nuovo consenso confermato",confirmRelease:"Conferma rilascio manuale",holdStatus:"Blocco per bounce",held:"Bloccato",notHeld:"Non bloccato",holdRemaining:"Evidenze rimanenti",completeEvidence:"Evidenze complete",incompleteEvidence:"Evidenze incomplete: la riconciliazione non può rimuovere il blocco.",reconcileHold:"Valuta riconciliazione",reconcileWarning:"Trasferisce fino a 100 evidenze in esclusioni permanenti per hard bounce. Solo il server determina se il blocco può essere rimosso.",confirmReconcile:"Conferma riconciliazione",
  newKey:"Nuova chiave API",keyName:"Nome chiave",keyLifetime:"Durata (giorni, 1–365)",grantHelp:"Seleziona autorizzazioni email.send esplicite. I membri dei gruppi possono cambiare; il server verifica le autorizzazioni.",selectedGrants:"Autorizzazioni selezionate",removeGrant:"Rimuovi autorizzazione",senderGrant:"Mittente",groupGrant:"Gruppo",issueKey:"Emetti chiave",rotateKey:"Ruota chiave",confirmRotate:"Conferma rotazione",rotateWarning:"La rotazione revoca subito la vecchia credenziale e conserva le autorizzazioni.",secretWarning:"Salva subito la credenziale in modo sicuro. Non è recuperabile. Scompare quando la nascondi, lasci la pagina o dopo due minuti.",dismissSecret:"Nascondi credenziale definitivamente",replacement:"ID sostituzione",uncertainKey:"L’emissione o la rotazione potrebbe essere riuscita. Ricarica e verifica l’elenco delle chiavi prima di un’altra operazione.",reviewedKeys:"Ho verificato l’elenco delle chiavi",
  groups:"Gruppi mittenti",loadGroups:"Carica gruppi mittenti",groupName:"Nome gruppo",createGroup:"Crea gruppo",groupSenderHelp:"Seleziona un mittente attivo da aggiungere a un gruppo.",groupMembers:"Membri",addMember:"Aggiungi mittente selezionato",removeMember:"Rimuovi membro",noGroups:"Nessun gruppo mittenti.",nextSenders:"Pagina mittenti successiva",nextGroups:"Pagina gruppi successiva",conflict:"Lo stato è cambiato o l’operazione non è consentita. Ricarica prima di riprovare.",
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
