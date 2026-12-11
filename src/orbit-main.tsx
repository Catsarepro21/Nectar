import { useEffect, useState, useRef, useCallback } from "react";
import { createRoot } from "react-dom/client";
import { motion, MotionConfig, AnimatePresence } from "framer-motion";
import { invoke } from "@tauri-apps/api/core";
import { getCurrentWindow } from "@tauri-apps/api/window";
import { ChevronLeft, ChevronRight, X, LayoutGrid, Monitor } from "lucide-react";
import { initTheme } from "./theme";
import "./surfaces.css";
import "./tahoe.css";
import "./orbit.css";
import { ShellErrorBoundary } from "./components/ShellErrorBoundary";

type Entry = { hwnd:number; name:string; title:string; path:string; icon:string|null; focused_at:number; current:boolean };
type HeldSelection = { index: number; revision: number };
type Entries = { rows: Entry[]; selection: HeldSelection | null };
const orbitWindow = getCurrentWindow();
const held = orbitWindow.label.startsWith("orbit-hold-");
const PAGE_SIZE = 12;
const wrap = (n:number, total:number) => total > 0 ? (n % total + total) % total : 0;
export function Orbit() {
  const [items,setItems] = useState<Entry[]>([]);
  const [selected,setSelected] = useState(0);
  const [icons,setIcons] = useState<Record<number,string>>({});
  const [preview,setPreview] = useState<{hwnd:number;src:string}|null>(null);
  const [error,setError] = useState("");
  const [ready,setReady] = useState(false);
  const [list,setList] = useState(false);
  const busy = useRef(false);
  const closing = useRef(false);
  const openAt = useRef(0);
  const selectionRevision = useRef(-1);
  const selection = items[selected];
  const page = Math.floor(selected / PAGE_SIZE);
  const visible = items.slice(page * PAGE_SIZE,(page+1)*PAGE_SIZE);
  const pageCount = Math.max(1,Math.ceil(items.length/PAGE_SIZE));
  const close = useCallback(() => {
    if(closing.current || busy.current) return;
    closing.current = true;
    void invoke("orbit_close").catch(() => { closing.current = false; });
  },[]);
  const activate = useCallback(async (item:Entry|undefined) => {
    if(held || !item || busy.current || closing.current) return;
    busy.current=true;
    try { await invoke("orbit_select",{hwnd:item.hwnd}); }
    catch { setError("That window is no longer available. Choose another."); busy.current=false; }
  },[]);
  useEffect(()=>initTheme(),[]);
  useEffect(()=>{
    let alive=true;
    let unlisten: (() => void) | undefined;
    let frame = 0;
    const acceptSelection = (selection: HeldSelection) => {
      if (alive && selection.revision > selectionRevision.current) {
        selectionRevision.current = selection.revision;
        setSelected(selection.index);
      }
    };
    const show = () => {
      if (!alive) return;
      openAt.current = Date.now();
      void invoke<HeldSelection | null>("orbit_ready").then(current => {
        if (current) acceptSelection(current);
      }).catch(close);
    };
    void (async () => {
      if (held) {
        const remove = await orbitWindow.listen<HeldSelection>("orbit-held-selection", event => acceptSelection(event.payload));
        if (!alive) { remove(); return; }
        unlisten = remove;
      }
      const { rows, selection } = await invoke<Entries>("orbit_entries");
      if (!alive) return;
      setItems(rows);
      if (selection) acceptSelection(selection);
      else setSelected(rows.length > 1 && rows[0].current ? 1 : 0);
      setReady(true);
      // Windows may throttle animation frames while the held WebView is hidden.
      if (held) show();
      else frame = requestAnimationFrame(() => { frame = requestAnimationFrame(show); });
    })().catch(() => {
      if (!alive) return;
      if (held) close();
      else {
        setError("Could not enumerate windows.");
        setReady(true);
        show();
      }
    });
    return () => {
      alive = false;
      unlisten?.();
      cancelAnimationFrame(frame);
    };
  },[close]);
  useEffect(()=>{
    let alive=true;
    // Only fetch icons for the currently visible page. Existing native icon cache is shared.
    for(const item of items.slice(page*PAGE_SIZE,(page+1)*PAGE_SIZE)){
      if(item.icon) continue;
      void invoke<string|null>("get_app_icon",{path:item.path,name:item.name,hwnd:item.hwnd}).then(src=>{
        if(alive && src) setIcons(prev=>({...prev,[item.hwnd]:src}));
      }).catch(()=>{});
    }
    return ()=>{alive=false;};
  },[items,page]);
  useEffect(()=>{
    let alive=true;
    if(selection) void invoke<string|null>("orbit_preview",{hwnd:selection.hwnd}).then(src=>{
      if(alive) setPreview(src ? {hwnd:selection.hwnd,src}:null);
    }).catch(()=>{if(alive)setPreview(null);});
    return ()=>{alive=false;};
  },[selection]);
  useEffect(()=>{
    if (held) return;
    const key=(e:KeyboardEvent)=>{
      if(e.key.toLowerCase()==="l" && !e.altKey && !e.ctrlKey && !e.metaKey){e.preventDefault();setList(v=>!v);return;}
      if(e.key==="Escape"){e.preventDefault();close();return;}
      if(e.key==="Enter"){e.preventDefault();void activate(selection);return;}
      if(["Tab","ArrowRight","ArrowDown","ArrowLeft","ArrowUp"].includes(e.key)){
        e.preventDefault();
        const delta=e.shiftKey&&e.key==="Tab"||e.key==="ArrowLeft"||e.key==="ArrowUp"?-1:1;
        setSelected(i=>wrap(i+delta,items.length));
      }
      if(e.key==="Home"){e.preventDefault();setSelected(0);}
      if(e.key==="End"){e.preventDefault();setSelected(Math.max(0,items.length-1));}
    };
    const blur=()=>{if(ready && openAt.current && Date.now()-openAt.current>350)close();};
    window.addEventListener("keydown",key);
    window.addEventListener("blur",blur);
    return ()=>{window.removeEventListener("keydown",key);window.removeEventListener("blur",blur);};
  },[activate,close,items.length,selection,ready]);
  const iconFor=(entry:Entry,size=30)=>{
    const src=entry.icon||icons[entry.hwnd];
    return src ? <img src={src} width={size} height={size} alt="" draggable={false}/> : <Monitor size={size*0.7} aria-hidden="true"/>;
  };
  return <MotionConfig reducedMotion="user">
    <motion.main className={"orbit"+(!list && items.length ? " orbit-radial" : "")} aria-label="Orbit window switcher; press L for list view" aria-keyshortcuts="L" initial={{opacity:0,scale:.96}} animate={{opacity:1,scale:1}} transition={{type:"spring",stiffness:360,damping:32}}
      onWheel={e=>{if(!held && Math.abs(e.deltaY)>0)setSelected(i=>wrap(i+(e.deltaY>0?1:-1),items.length));}}>
      <header className="orbit-header"><span>Nectar <strong>Orbit</strong></span><div><button title="Change layout" aria-label="Change layout" aria-pressed={list} onClick={()=>setList(v=>!v)}><LayoutGrid size={17}/></button><button title="Close" aria-label="Close" onClick={close}><X size={18}/></button></div></header>
      {!items.length ? <div className="orbit-empty"><Monitor size={38}/><strong>{error||"No open windows"}</strong><button onClick={close}>Close</button></div> :
      list ? <div className="orbit-list" role="listbox" aria-label="Open windows">{items.map((item,i)=><button key={item.hwnd} role="option" aria-selected={i===selected} onMouseEnter={()=>setSelected(i)} onClick={()=>void activate(item)}>{iconFor(item,28)}<span><strong>{item.name}</strong><small>{item.title}</small></span></button>)}</div> :
      <div className="orbit-wheel" role="group" aria-label="Open windows">
        <div className="orbit-rim"/>
        {visible.map((item,i)=>{
          const index=page*PAGE_SIZE+i;
          const count=visible.length;
          const radiusPct=count<=4?36:count<=7?39:41.5;
          const nodePx=count<=6?66:count<=9?58:52;
          const iconPx=count<=6?34:count<=9?30:26;
          const angle=i*2*Math.PI/count-Math.PI/2;
          const x=50+radiusPct*Math.cos(angle),y=50+radiusPct*Math.sin(angle);
          return <button key={item.hwnd} className={"orbit-node"+(selected===index?" selected":"")} style={{left:x+"%",top:y+"%",width:nodePx+"px",height:nodePx+"px"}} aria-label={item.title||item.name} aria-pressed={selected===index} title={item.title} onMouseEnter={()=>{if(!held)setSelected(index);}} onFocus={()=>{if(!held)setSelected(index);}} onClick={()=>void activate(item)}>{iconFor(item,iconPx)}</button>;
        })}
        <button className="orbit-center" onClick={()=>void activate(selection)} aria-label={selection?"Switch to "+selection.title:"Switch window"}>
          <AnimatePresence mode="wait" initial={false}><motion.div key={selection?.hwnd} className="orbit-preview" initial={{opacity:0,scale:.98}} animate={{opacity:1,scale:1}} exit={{opacity:0}} transition={{duration:.12}}>
            {selection && preview?.hwnd===selection.hwnd ? <img className="orbit-thumbnail" src={preview.src} alt=""/> : selection && <div className="orbit-hero-icon">{iconFor(selection,65)}</div>}
          </motion.div></AnimatePresence>
          <strong>{selection?.name}</strong><small>{selection?.title}</small>
        </button>
      </div>}
      <footer className="orbit-footer"><div className="orbit-pages"><button aria-label="Previous page" disabled={pageCount<2} onClick={()=>setSelected(wrap(page-1,pageCount)*PAGE_SIZE)}><ChevronLeft size={16}/></button><span>{page+1} / {pageCount}</span><button aria-label="Next page" disabled={pageCount<2} onClick={()=>setSelected(wrap(page+1,pageCount)*PAGE_SIZE)}><ChevronRight size={16}/></button></div><span>Tab / arrows · Enter · Esc</span><span>{items.length} windows</span></footer>
      {error&&items.length>0&&<div role="status" className="orbit-error">{error}</div>}
    </motion.main>
  </MotionConfig>;
}
if (!(window as unknown as Record<string, unknown>).__NECTAR_PREVIEW_HOST__) {
  createRoot(document.getElementById("root")!).render(<ShellErrorBoundary surfaceName="Orbit"><Orbit/></ShellErrorBoundary>);
}
