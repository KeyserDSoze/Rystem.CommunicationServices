import {test,expect,Page} from "@playwright/test";
import {section} from "./dns-mock";
const tenantId="22222222-2222-4222-8222-222222222222";
const identity={id:"11111111-1111-4111-8111-111111111111",tenantId,username:"synthetic",mustChangePassword:false,isPlatformAdministrator:false};
const id=(n:number)=>"33333333-3333-4333-8333-"+String(n).padStart(12,"0");
const domain=(n:number)=>({id:id(n),name:`d${n}.example.test`,txtName:`_rystem-verification.d${n}.example.test`,
 txtValue:"synthetic-proof",verified:false,verifiedUntil:null,claimed:true,enabled:true});

// code: status, English, Italian
const codes:Record<string,[number,string,string]>={
 already_exists:[409,"That name or address is already in use. Reload the list or choose another one.","Nome o indirizzo già in uso. Ricarica l’elenco o scegline un altro."],
 content_check_unavailable:[503,"This message was not sent: it could not be checked for spam and abuse. Try again in a few minutes.","Il messaggio non è stato inviato: non è stato possibile controllare che non sia spam o un abuso. Riprova tra qualche minuto."],
 content_rejected:[422,"This message was not sent: it looks like spam or abuse. Change its content and try again.","Il messaggio non è stato inviato: sembra spam o un abuso. Cambiane il contenuto e riprova."],
 conflict:[409,"The state changed or the operation is not allowed. Reload before trying again.","Lo stato è cambiato o l’operazione non è consentita. Ricarica prima di riprovare."],
 csrf_invalid:[400,"This page is out of date. Refresh the session and try again.","La pagina non è aggiornata. Aggiorna la sessione e riprova."],
 dns_record_missing:[422,"DNS record not found. Publish the TXT name and value shown for this item, wait for DNS propagation, then retry.","Record DNS non trovato. Pubblica il nome e il valore TXT mostrati per questo elemento, attendi la propagazione DNS e riprova."],
 dns_unavailable:[503,"DNS could not be reached, so nothing was checked. Try again in a few minutes.","DNS non raggiungibile: non è stato verificato nulla. Riprova tra qualche minuto."],
 direct_preflight_required:[409,"Direct delivery can be enabled only after at least one sending address passed every check. Run the checks and solve what they report.","La consegna diretta si può attivare solo dopo che almeno un indirizzo di invio ha superato tutti i controlli. Esegui i controlli e risolvi ciò che segnalano."],
 direct_unavailable:[400,"Direct delivery is switched off on this platform.","La consegna diretta è disattivata su questa piattaforma."],
 sender_domain_not_ready:[409,"The sender domain is not ready for direct delivery. Open Domains and publish the missing records.","Il dominio mittente non è pronto per la consegna diretta. Apri Domini e pubblica i record mancanti."],
 domain_not_allowed:[400,"This domain cannot be used. Enter a public domain you own, without protocol or path.","Questo dominio non può essere usato. Inserisci un dominio pubblico di tua proprietà, senza protocollo o percorso."],
 domain_not_verified:[409,"The domain is not verified. Open Domains, publish the TXT record, verify it, then try again.","Il dominio non è verificato. Apri Domini, pubblica il record TXT, verificalo e riprova."],
 domain_unavailable:[409,"This domain cannot be verified or used now. Check that it is enabled; if it is, contact the platform operator.","Questo dominio ora non può essere verificato o usato. Controlla che sia abilitato; se lo è, contatta l’operatore della piattaforma."],
 feature_disabled:[404,"This feature is switched off on this server. Ask the platform operator to enable it.","Questa funzione è disattivata su questo server. Chiedi all’operatore della piattaforma di attivarla."],
 forbidden:[403,"You do not have permission for this action.","Non hai il permesso per questa azione."],
 invalid_credentials:[401,"Sign-in failed. Check the organization ID, username and password.","Accesso non riuscito. Controlla ID organizzazione, nome utente e password."],
 invalid_request:[400,"The request was not accepted. Check the information entered.","Richiesta non accettata. Controlla i dati inseriti."],
 last_administrator:[409,"The last enabled administrator cannot be disabled. Create or enable another one first.","L’ultimo amministratore abilitato non può essere disabilitato. Creane o abilitane prima un altro."],
 limit_reached:[409,"A limit was reached. Remove or revoke something no longer used, then try again.","È stato raggiunto un limite. Rimuovi o revoca ciò che non usi più e riprova."],
 method_not_allowed:[405,"The request was not accepted. Check the information entered.","Richiesta non accettata. Controlla i dati inseriti."],
 not_found:[404,"This item no longer exists. Reload the list.","Questo elemento non esiste più. Ricarica l’elenco."],
 password_rejected:[400,"Password not accepted. Check the current password; a new one needs at least 15 characters, a temporary one at least 20.","Password non accettata. Controlla quella attuale; una nuova richiede almeno 15 caratteri, una temporanea almeno 20."],
 relay_address_not_allowed:[400,"The relay address is not allowed. Use a relay reachable on a public address.","L’indirizzo del relay non è consentito. Usa un relay raggiungibile su un indirizzo pubblico."],
 relay_host_invalid:[400,"The relay host is not valid. Enter a host name or IP address, without protocol or port.","L’host del relay non è valido. Inserisci un nome host o un indirizzo IP, senza protocollo né porta."],
 relay_password_required:[400,"Enter the relay password again: the host, port, security or username changed, or none is saved.","Inserisci di nuovo la password del relay: host, porta, sicurezza o nome utente sono cambiati, oppure non è salvata."],
 relay_port_not_allowed:[400,"The relay port is not allowed. Use 465, 587 or 2525.","La porta del relay non è consentita. Usa 465, 587 o 2525."],
 relay_required:[400,"Enter the settings of your relay before selecting it.","Inserisci le impostazioni del tuo relay prima di selezionarlo."],
 request_too_large:[413,"The request is too large. Shorten it and try again.","La richiesta è troppo grande. Accorciala e riprova."],
 return_path_unavailable:[400,"The aligned return path needs the platform's bounce host: the platform administrator sets it under direct delivery.","Il return path allineato richiede l’host di bounce della piattaforma: lo imposta l’amministratore di piattaforma nella consegna diretta."],
 sending_limit_reached:[429,"The sending limit of your organization is reached. Try again later.","Il limite di invio della tua organizzazione è stato raggiunto. Riprova più tardi."],
 sending_paused:[403,"Sending is paused for your organization. Open Sending limits to see why.","L’invio della tua organizzazione è sospeso. Apri Limiti di invio per sapere perché."],
 too_many_recipients:[422,"Too many recipients for one message. Send to fewer addresses.","Troppi destinatari per un solo messaggio. Invia a meno indirizzi."],
 sender_address_invalid:[409,"The sender address is not valid for this domain. Use an address at the selected domain.","L’indirizzo mittente non è valido per questo dominio. Usa un indirizzo del dominio selezionato."],
 throttled:[429,"Too many attempts. Try again later.","Troppi tentativi. Riprova più tardi."],
 transport_not_allowed:[403,"The platform operator does not allow this delivery option.","L’operatore della piattaforma non consente questa opzione di consegna."],
 unauthorized:[401,"Your session ended. Sign in again.","La sessione è terminata. Accedi di nuovo."],
 unexpected:[500,"Service unavailable. Try again.","Servizio non disponibile. Riprova."],
 version_conflict:[409,"The data changed after it was loaded. Reload and try again.","I dati sono cambiati dopo il caricamento. Ricarica e riprova."]
};

type Answer={status:number;body:string};
async function portal(page:Page,answer:()=>Answer,domains=1,signedIn=true){
 await page.route("**/api/admin/**",async route=>{
   const path=new URL(route.request().url()).pathname,json=(value:unknown)=>route.fulfill({json:value});
   if(path.endsWith("/auth/me"))return signedIn?json(identity):route.fulfill({status:401});
   if(path.endsWith("/auth/csrf"))return json({token:"synthetic-csrf"});
   // The overview's own read; these tests are about actions.
   if(path.endsWith("/email/readiness"))return route.fulfill({status:404});
   if(path.endsWith("/domains")&&route.request().method()==="GET")
     return json(Array.from({length:domains},(_,n)=>domain(n+1)));
   if(path.endsWith("/dkim"))return json([]);
   const {status,body}=answer();
   return route.fulfill({status,contentType:"application/json",body});
 });
 await page.goto("/");
}
// The manual verification of the nth domain, the action these tests take.
async function openDomains(page:Page,n=1){
 await section(page,"Domains section");
 await page.getByRole("button",{name:`Advanced: d${n}.example.test`,exact:true}).click();
}
const refusal=(code:string,status:number):Answer=>({status,body:JSON.stringify({code,detail:"private-backend-detail"})});
const alert=(page:Page)=>page.getByRole("alert");

for(const [code,[status,english,italian]] of Object.entries(codes).filter(([code])=>!["unauthorized","invalid_credentials"].includes(code))){
 test(`${code} is explained in both languages`,async({page})=>{
   await portal(page,()=>refusal(code,status));
   await openDomains(page);
   await page.getByRole("button",{name:"Verify DNS",exact:true}).click();
   await expect(alert(page)).toHaveText(english);
   await page.getByRole("button",{name:"Italiano",exact:true}).click();
   await expect(alert(page)).toHaveText(italian);
   await expect(page.getByText("private-backend-detail")).toHaveCount(0);
 });
}

test("a failed sign-in and an ended session have their own messages",async({page})=>{
 await portal(page,()=>refusal("invalid_credentials",401),1,false);
 await page.getByLabel("Username",{exact:true}).fill("synthetic");
 await page.getByLabel("Password",{exact:true}).fill("synthetic-secret");
 await page.getByRole("button",{name:"Sign in",exact:true}).click();
 await expect(alert(page)).toHaveText(codes.invalid_credentials[1]);
 await page.getByRole("button",{name:"Italiano",exact:true}).click();
 await expect(alert(page)).toHaveText(codes.invalid_credentials[2]);
 await page.unrouteAll();
 await portal(page,()=>refusal("unauthorized",401));
 await openDomains(page);
 await page.getByRole("button",{name:"Verify DNS",exact:true}).click();
 await expect(alert(page)).toHaveText(codes.unauthorized[1]);
 await expect(page.getByRole("button",{name:"Sign in",exact:true})).toBeVisible();
});

test("unknown codes and unreadable answers fall back on the status",async({page})=>{
 let answer:Answer={status:422,body:""};
 await portal(page,()=>answer);
 await openDomains(page);
 const verify=page.getByRole("button",{name:"Verify DNS",exact:true});
 for(const [next,message] of [
   [{status:422,body:""},codes.invalid_request[1]],
   [{status:422,body:"<html>private-backend-detail</html>"},codes.invalid_request[1]],
   [refusal("private_backend_detail",409),codes.conflict[1]],
   [refusal("toString",403),codes.forbidden[1]],
   [{status:404,body:"null"},codes.not_found[1]],
   [{status:502,body:"private-backend-detail"},codes.unexpected[1]]
 ] as [Answer,string][]){
   answer=next;
   await verify.click();
   await expect(alert(page)).toHaveText(message);
 }
 await expect(page.getByText(/private.backend.detail/)).toHaveCount(0);
});

test("the message is visible on a narrow screen next to an action far down the page",async({page})=>{
 await page.setViewportSize({width:360,height:640});
 await portal(page,()=>refusal("dns_record_missing",422),8);
 await openDomains(page,8);
 const last=page.getByRole("button",{name:"Verify DNS",exact:true}).last();
 await last.scrollIntoViewIfNeeded();
 await last.click();
 await expect(alert(page)).toHaveText(codes.dns_record_missing[1]);
 await expect(alert(page)).toBeInViewport({ratio:1});
});
