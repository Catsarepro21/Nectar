import { useEffect, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { Laptop, Radio, Smartphone, RefreshCw, Upload, Download } from "lucide-react";
import "./nectarDrop.css";

type Peer = { id: string; name: string; model: string; protocol: string; busy: boolean; state: string; progress: number };
type Snapshot = { state: string; looking: boolean; devices: Peer[]; pendingIncomingCount: number; sendToSupported: boolean };
const labels: Record<string,string> = { airdrop:"AirDrop", quickshare:"Quick Share", "quick-share":"Quick Share", qs:"Quick Share", mta2:"Android MTA", localsend:"LocalSend", xiaomi:"Xiaomi Share", huawei:"Huawei Share" };

export function CompanionPanel() {
  const [connected, setConnected] = useState(false);
  const [snapshot,setSnapshot] = useState<Snapshot | null>(null);
  const [error,setError] = useState("");
  const [busy,setBusy] = useState(false);
  const alive = useRef(false);
  const inFlight = useRef(false);
  useEffect(() => { alive.current = true; return () => {alive.current = false;}; }, []);
  async function refresh() {
    if (inFlight.current) return;
    inFlight.current = true; setBusy(true);
    try {
      const next = await invoke<Snapshot>("companion_snapshot");
      if (alive.current) { setSnapshot(next); setConnected(true); setError(""); }
    } catch {
      if (alive.current) { setSnapshot(null); setConnected(false); setError("Start the patched NekoDrop companion with its bridge enabled, then reconnect."); }
    } finally {inFlight.current = false; if (alive.current) setBusy(false);}
  }
  async function action(command: "companion_open_send" | "companion_open_receive" | "companion_send_to", peer?: string) {
    if (inFlight.current) return;
    inFlight.current = true; setBusy(true); setError("");
    try { await invoke(command, peer ? {peer} : {}); }
    catch { if (alive.current) setError("NekoDrop could not open the requested dialog. Refresh and try again."); }
    finally { inFlight.current = false; if (alive.current) setBusy(false); }
  }
  // Only refresh after explicit connection, only while this panel is mounted and visible.
  useEffect(() => {
    if (!connected) return;
    const timer = window.setInterval(() => { if (!document.hidden && !inFlight.current) void refresh(); }, 2500);
    return () => window.clearInterval(timer);
  }, [connected]);
  return <section className="nd-shell nd-companion" aria-label="Nectar Drop">
    <header className="nd-header"><div className="nd-brand"><div className="nd-brand-orb"><Radio size={18}/></div><div><h2 className="nd-title">Nectar Drop</h2><p className="nd-subtitle">Native sharing via NekoDrop</p></div></div>
      <button className="nd-btn" type="button" disabled={busy} onClick={() => void refresh()}><RefreshCw size={13}/>{connected ? "Refresh" : "Connect"}</button></header>
    {error && <div className="nd-error-banner" role="status">{error}</div>}
    {!connected ? <p className="nd-companion-note">Connect only when you want to share. No drivers or background network services are started by Nectar.</p> : <>
      <div className="nd-companion-actions">
        <button className="nd-btn" disabled={busy} onClick={() => void action("companion_open_send")}><Upload size={14}/> Find / send</button>
        <button className="nd-btn" disabled={busy} onClick={() => void action("companion_open_receive")}><Download size={14}/> Incoming ({snapshot?.pendingIncomingCount ?? 0})</button>
      </div>
      <div className="nd-radar nd-companion-radar">
        <div className="nd-radar-rings" aria-hidden="true"><span className="nd-radar-ring nd-radar-ring--1"/><span className="nd-radar-ring nd-radar-ring--2"/><span className="nd-radar-ring nd-radar-ring--3"/></div>
        <div className="nd-radar-self"><div className="nd-radar-self-core"><Radio size={18}/></div><span className="nd-radar-self-name">This PC</span><span className="nd-radar-self-sub">{snapshot?.looking ? "Discovery active" : "Open Find / send to discover devices"}</span></div>
        <div className="nd-peers-grid">
          {snapshot?.devices.map(peer => <button key={peer.id} type="button" className="nd-peer-card" disabled={busy || peer.busy || !snapshot.sendToSupported} onClick={() => void action("companion_send_to",peer.id)}>
            <div className="nd-peer-avatar">{/mac|desktop|windows|laptop/i.test(peer.model) ? <Laptop size={22}/> : <Smartphone size={22}/>}</div>
            <div className="nd-peer-name">{peer.name || "Nearby device"}</div><span className="nd-peer-meta">{labels[peer.protocol.toLowerCase()] ?? (peer.protocol || "Sharing")}</span>
            {peer.busy && <><progress max={1} value={peer.progress} aria-label="Transfer progress"/><span>{Math.round(peer.progress*100)}%</span></>}
            {!peer.busy && peer.state && <span className="nd-peer-meta">{peer.state}</span>}
          </button>)}
        </div>
        {!snapshot?.devices.length && <p className="nd-radar-empty">No nearby devices reported yet.</p>}
      </div>
      <p className="nd-companion-note">Choose a device to open the native file picker. Confirm all sends and incoming offers in NekoDrop. Transfer progress is read from the companion while this tab is open.</p>
    </>}
  </section>;
}
