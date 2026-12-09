export type NotificationSource = "windows" | "bluebubbles" | "gmail";

export type NotificationAppCategory =
  | "chat"
  | "mail"
  | "calendar"
  | "terminal"
  | "browser"
  | "media"
  | "system"
  | "default";

const CATEGORY_PATTERNS: ReadonlyArray<{
  category: Exclude<NotificationAppCategory, "default">;
  keywords: readonly string[];
}> = [
  {
    category: "calendar",
    keywords: [
      "calendar",
      "fantastical",
      "cron",
      "caldav",
      "reminders",
      "todoist",
    ],
  },
  {
    category: "mail",
    keywords: [
      "outlook",
      "gmail",
      "thunderbird",
      "proton mail",
      "protonmail",
      "mailspring",
      "bluemail",
      "airmail",
      "em client",
      "spark",
      "mail",
    ],
  },
  {
    category: "chat",
    keywords: [
      "slack",
      "discord",
      "microsoft teams",
      "teams",
      "whatsapp",
      "telegram",
      "signal",
      "messenger",
      "messages",
      "skype",
      "element",
      "mattermost",
      "zulip",
      "wechat",
      "viber",
      "bluebubbles",
      "phone link",
      "your phone",
    ],
  },
  {
    category: "terminal",
    keywords: [
      "vs code",
      "vscode",
      "visual studio",
      "windows terminal",
      "terminal",
      "powershell",
      "command prompt",
      "cmd",
      "github",
      "gitlab",
      "cursor",
      "windsurf",
      "intellij",
      "webstorm",
      "pycharm",
      "rider",
      "jetbrains",
      "docker",
      "wsl",
      "warp",
      "alacritty",
      "wezterm",
      "neovim",
    ],
  },
  {
    category: "browser",
    keywords: [
      "chrome",
      "microsoft edge",
      "edge",
      "firefox",
      "brave",
      "arc",
      "opera",
      "vivaldi",
      "safari",
      "waterfox",
      "librewolf",
    ],
  },
  {
    category: "media",
    keywords: [
      "spotify",
      "apple music",
      "music",
      "youtube",
      "vlc",
      "tidal",
      "foobar",
      "soundcloud",
      "plex",
      "itunes",
      "deezer",
      "twitch",
      "netflix",
      "media player",
    ],
  },
  {
    category: "system",
    keywords: [
      "windows security",
      "defender",
      "security",
      "settings",
      "windows update",
      "update",
      "system",
      "file explorer",
      "explorer",
      "onedrive",
      "snipping",
      "microsoft store",
      "firewall",
      "backup",
      "battery",
      "bluetooth",
      "wi-fi",
      "network",
      "clock",
      "alarm",
      "timer",
    ],
  },
];

export function resolveNotificationAppCategory(
  appName: string,
  source: NotificationSource
): NotificationAppCategory {
  if (source === "bluebubbles") return "chat";
  if (source === "gmail") return "mail";

  const normalized = appName.trim().toLowerCase();
  if (!normalized) return "default";

  for (const entry of CATEGORY_PATTERNS) {
    if (entry.keywords.some((keyword) => normalized.includes(keyword))) {
      return entry.category;
    }
  }

  return "default";
}
