/** What a template asks a value for, built from the names the server found in it. */
export interface Field {name:string;path:string;kind:"text"|"flag"|"list"|"group";fields:Field[]}
export type Value=string|number|boolean|Value[]|{[name:string]:Value};
type Shape={variables:string[];lists:string[];flags:string[]};

export function fieldsOf({variables,lists,flags}:Shape):Field[]{
  const root:Field[]=[];
  for(const variable of variables){
    let level=root,path="";
    for(const name of variable.split(".")){
      path=path?path+"."+name:name;
      let field=level.find(x=>x.name===name);
      if(!field){field={name,path,kind:lists.includes(path)?"list":flags.includes(path)?"flag":"text",fields:[]};level.push(field);}
      level=field.fields;
    }
  }
  const groups=(fields:Field[]):Field[]=>fields.map(x=>({...x,fields:groups(x.fields),kind:x.fields.length&&x.kind!=="list"?"group":x.kind}));
  return groups(root);
}

const own=(sample:unknown,name:string):unknown=>
  sample&&typeof sample==="object"&&!Array.isArray(sample)&&Object.hasOwn(sample,name)?(sample as Record<string,unknown>)[name]:undefined;
// Without an example yet, the name itself shows where the value goes.
const scalar=(sample:unknown,name:string):Value=>
  typeof sample==="string"||typeof sample==="number"||typeof sample==="boolean"?sample:name;
function one(field:Field,sample:unknown):Value{
  if(field.kind==="group")return fill(field.fields,sample);
  if(field.kind==="flag")return sample===true;
  if(field.kind==="list")return (Array.isArray(sample)?sample:[undefined])
    .map(item=>field.fields.length?fill(field.fields,item):scalar(item,field.name));
  return scalar(sample,field.name);
}
/** The variables to send: every field, with the sample's value where it has one. */
export function fill(fields:Field[],sample:unknown):{[name:string]:Value}{
  return Object.fromEntries(fields.map(x=>[x.name,one(x,own(sample,x.name))]));
}

// An image in place of anything that would be fetched from elsewhere.
const placeholder="data:image/svg+xml;charset=utf-8,"+encodeURIComponent(
  '<svg xmlns="http://www.w3.org/2000/svg" width="120" height="48"><rect width="100%" height="100%" fill="#e5e7eb"/><text x="60" y="28" font-family="sans-serif" font-size="11" text-anchor="middle" fill="#4b5563">image</text></svg>');
// It comes before anything of the template, so nothing in it can loosen the policy or move where a link opens.
const policy='<!doctype html><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src \'none\'; style-src \'unsafe-inline\'; img-src data:"><base target="_blank">';

/** The document of the sandboxed preview. Parsing here neither runs nor loads anything. */
export function previewDocument(html:string):string{
  const parsed=new DOMParser().parseFromString(html,"text/html");
  parsed.querySelectorAll("script,link,meta,base,iframe,frame,object,embed,source,image").forEach(x=>x.remove());
  parsed.querySelectorAll("img,input[type=image]").forEach(x=>{
    if(!/^data:image\//i.test(x.getAttribute("src")??""))x.setAttribute("src",placeholder);
    x.removeAttribute("srcset");
  });
  parsed.querySelectorAll("[background],[poster]").forEach(x=>{x.removeAttribute("background");x.removeAttribute("poster");});
  parsed.querySelectorAll("*").forEach(x=>{for(const attribute of Array.from(x.attributes))if(/^on/i.test(attribute.name))x.removeAttribute(attribute.name);});
  return policy+parsed.documentElement.outerHTML;
}
