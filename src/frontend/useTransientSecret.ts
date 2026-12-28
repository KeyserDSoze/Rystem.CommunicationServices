import {useEffect,useState} from "react";
import {AppState} from "react-native";

/** A secret that is shown once: gone after two minutes and as soon as the page is left, and never stored. */
export function useTransientSecret<T>(){
  const [secret,setSecret]=useState<T|null>(null);
  const forget=()=>setSecret(null);
  useEffect(()=>{
    if(!secret) return;
    const timer=setTimeout(forget,120000);
    const listener=AppState.addEventListener("change",state=>{if(state!=="active")forget();});
    const hide=()=>{if(typeof document!=="undefined"&&document.visibilityState!=="visible")forget();};
    if(typeof document!=="undefined")document.addEventListener("visibilitychange",hide);
    if(typeof window!=="undefined")window.addEventListener("pagehide",forget);
    hide();
    return ()=>{clearTimeout(timer);listener.remove();if(typeof document!=="undefined")document.removeEventListener("visibilitychange",hide);if(typeof window!=="undefined")window.removeEventListener("pagehide",forget);};
  },[secret]);
  // An answer that arrives while the page is away is not shown later.
  const disclose=(value:T)=>{if(typeof document==="undefined"||document.visibilityState==="visible")setSecret(()=>value);};
  return [secret,disclose,forget] as const;
}
