import { useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";

export interface CalEvent {
  uid: string;
  calendar: string;
  color: string | null;
  title: string;
  location: string | null;
  allDay: boolean;
  start: number;
  end: number;
}

export interface AccountView {
  calendars: number;
  events: number;
  syncedAt: number | null;
  error: string | null;
}

export interface LinkView {
  id: string;
  name: string;
  provider: string;
  events: number;
  syncedAt: number | null;
  error: string | null;
}

export interface CaldavState {
  connected: boolean;
  syncedAt: number | null;
  account: AccountView | null;
  links: LinkView[];
  calendars: { name: string; color: string | null }[];
  events: CalEvent[];
  loading: boolean;
}

type CaldavPayload = Omit<CaldavState, "loading">;

const EMPTY: CaldavState = { connected: false, syncedAt: null, account: null, links: [], calendars: [], events: [], loading: true };

export function useCaldav(): CaldavState {
  const [state, setState] = useState<CaldavState>(EMPTY);

  useEffect(() => {
    let alive = true;
    invoke<CaldavPayload>("caldav_get_cache")
      .then((s) => alive && setState({ ...s, loading: false }))
      .catch(() => alive && setState((prev) => ({ ...prev, loading: false })));
    const unlisten = listen<CaldavPayload>("caldav-updated", (e) => setState({ ...e.payload, loading: false }));
    return () => {
      alive = false;
      unlisten.then((fn) => fn());
    };
  }, []);

  return state;
}
