import {useEffect,useRef} from "react";
export type Perform=(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;

/** A section's first load, run once when it opens. A load that could not start because something else
 * was running is tried again when that ends; one that failed is not repeated by itself. */
export function useAutoLoad(busy:boolean,perform:Perform,load:()=>Promise<void>){
  const started=useRef(false);
  useEffect(()=>{
    if(busy||started.current)return;
    void perform(async()=>{started.current=true;await load();},true);
  },[busy]);
}
