export interface UnifiedNotification {
  id: string;
  source: "windows" | "bluebubbles" | "gmail";
  nativeId?: number;
  chatGuid?: string;
  webUrl?: string;
  appName: string;
  appId?: string;
  title: string;
  body: string;
  timestampMs: number;
}

export interface NotificationGroup {
  appName: string;
  source: "windows" | "bluebubbles" | "gmail";
  latestMs: number;
  items: UnifiedNotification[];
}

const CODE_TTL_MS = 5 * 60 * 1000;

/**
 * Only Outlook and BlueBubbles previews are eligible for local verification-code extraction.
 */
export function isVerificationSource(
  appName: string,
  appId = "",
  source: "windows" | "bluebubbles" | "gmail" = "windows"
): boolean {
  if (source === "bluebubbles" || source === "gmail") return true;
  const hay = `${appName} ${appId}`.toLowerCase();
  return (
    hay.includes("outlook") ||
    hay.includes("hxmail") ||
    hay.includes("bluebubbles") ||
    hay.includes("phone link") ||
    hay.includes("yourphone") ||
    hay.includes("messages") ||
    hay.includes("thunderbird")
  );
}

/**
 * Extracts a 4–8 digit verification/OTP code strictly when explicit verification context
 * appears in the preview text. Never persists or logs extracted codes.
 */
export function extractVerificationCode(text: string): string | null {
  const clean = text.trim();
  if (!clean || clean.length > 600) return null;

  const hasContext =
    /\b(verification|security|one[- ]time|otp|passcode|login|sign[- ]?in|2fa|two[- ]factor|auth(?:entication)?|confirm(?:ation)?)\s*(?:code|pin|passcode|token|number)?\b/i.test(
      clean
    ) || /\b(?:code|pin)\s*(?:is|:)\s*\d/i.test(clean);

  if (!hasContext) return null;

  // Prefer digits near "is" / ":" / "#" or standalone 4–8 digit (or 3-3 dashed) sequences.
  const nearLabel = clean.match(/(?:code|pin|otp|passcode|is|:|#)\s*[:#-]?\s*(\d{3}[-\s]\d{3}|\d{4,8})\b/i);
  if (nearLabel?.[1]) {
    const normalized = nearLabel[1].replace(/[-\s]/g, "");
    if (/^\d{4,8}$/.test(normalized)) return normalized;
  }

  const standalone = clean.match(/\b(\d{3}-\d{3}|\d{4,8})\b/);
  if (standalone?.[1]) {
    const normalized = standalone[1].replace(/-/g, "");
    if (/^\d{4,8}$/.test(normalized)) return normalized;
  }
  return null;
}

/**
 * Returns an ephemeral verification code for a notification if it is from Outlook or
 * BlueBubbles and within the 5-minute freshness window.
 */
export function getEphemeralCode(item: UnifiedNotification, nowMs = Date.now()): string | null {
  if (!isVerificationSource(item.appName, item.appId, item.source)) return null;
  if (item.timestampMs > 0 && nowMs - item.timestampMs > CODE_TTL_MS) return null;
  return extractVerificationCode(`${item.title} ${item.body}`);
}

export function groupNotificationsByApp(items: UnifiedNotification[]): NotificationGroup[] {
  const map = new Map<string, NotificationGroup>();
  for (const item of items) {
    const key = `${item.source}:${item.appName.toLowerCase()}`;
    const existing = map.get(key);
    if (existing) {
      existing.items.push(item);
      if (item.timestampMs > existing.latestMs) existing.latestMs = item.timestampMs;
    } else {
      map.set(key, {
        appName: item.appName,
        source: item.source,
        latestMs: item.timestampMs,
        items: [item],
      });
    }
  }
  return Array.from(map.values()).sort((a, b) => b.latestMs - a.latestMs);
}
