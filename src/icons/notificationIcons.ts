import {
  Bell,
  CalendarDays,
  Globe,
  Mail,
  MessageSquare,
  Music2,
  ShieldAlert,
  Terminal,
  type LucideIcon,
} from "lucide-react";
import {
  resolveNotificationAppCategory,
  type NotificationAppCategory,
  type NotificationSource,
} from "./appIcons";

const CATEGORY_ICONS: Record<NotificationAppCategory, LucideIcon> = {
  chat: MessageSquare,
  mail: Mail,
  calendar: CalendarDays,
  terminal: Terminal,
  browser: Globe,
  media: Music2,
  system: ShieldAlert,
  default: Bell,
};

export function getNotificationAppIcon(
  appName: string,
  source: NotificationSource
): LucideIcon {
  const category = resolveNotificationAppCategory(appName, source);
  return CATEGORY_ICONS[category];
}
