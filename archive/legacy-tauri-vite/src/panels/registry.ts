/**
 * Canonical Dynamic Island panel registry.
 * Centralizes panel icons and metadata so future modules do not bloat App.tsx.
 */
import {
  Bell,
  CalendarDays,
  ClipboardList,
  Clock3,
  Cpu,
  FolderOpen,
  Music2,
  Radio,
  Search,
  Send,
  SlidersHorizontal,
} from "lucide-react";
import type { PanelId } from "../panelOrder";

export const STUDIO_TAB_ICONS = {
  status: Clock3,
  "command-center": SlidersHorizontal,
  notifications: Bell,
  music: Music2,
  calendar: CalendarDays,
  hardware: Cpu,
  search: Search,
  clipboard: ClipboardList,
  shelf: FolderOpen,
  integrations: Radio,
  drop: Send,
} as const satisfies Record<PanelId, typeof Clock3>;

export interface NotchPanelDescriptor {
  id: PanelId;
  labelKey: `panel.${PanelId}`;
  icon: typeof Clock3;
}

export const NOTCH_PANEL_REGISTRY: readonly NotchPanelDescriptor[] = (
  Object.keys(STUDIO_TAB_ICONS) as PanelId[]
).map((id) => ({
  id,
  labelKey: `panel.${id}` as `panel.${PanelId}`,
  icon: STUDIO_TAB_ICONS[id],
}));
