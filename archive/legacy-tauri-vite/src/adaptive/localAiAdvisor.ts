/**
 * Opt-in local LLM advisor (Ollama / llama-server / LM Studio) for ambient RGB
 * moods and concise task nudges.
 *
 * Security & performance invariants:
 * - Strictly loopback endpoints only (127.0.0.1, localhost, [::1])
 * - Event/cooldown gated (default 10 min, clamped 5..30 min)
 * - Automatic pause during fullscreen, gaming mode, or eco profile
 * - SignalRGB effect suggestions are strictly validated against user-configured allowlist
 */
import type { ActivityName } from "./adaptiveConfig";

export const LOCAL_AI_KEYS = {
  enabled: "nectar-adaptive-local-ai-enabled",
  endpoint: "nectar-adaptive-local-ai-endpoint",
  model: "nectar-adaptive-local-ai-model",
  cooldownMin: "nectar-adaptive-local-ai-cooldown-min",
} as const;

export const DEFAULT_LOCAL_AI_CONFIG: LocalAiConfig = {
  enabled: false,
  endpoint: "http://127.0.0.1:11434/v1",
  model: "qwen2.5:0.5b",
  cooldownMinutes: 10,
};

export interface LocalAiConfig {
  enabled: boolean;
  endpoint: string;
  model: string;
  cooldownMinutes: number;
}

export interface LocalAiAdvice {
  shouldNudge: boolean;
  nudgeMessage: string | null;
  rgbEffect: string | null;
}

export function clampLocalAiCooldownMinutes(raw: number): number {
  if (!Number.isFinite(raw)) return 10;
  return Math.max(5, Math.min(30, Math.round(raw)));
}

export function normalizeLoopbackEndpoint(raw: string): string | null {
  const trimmed = raw.trim().replace(/\/+$/, "");
  if (!trimmed) return null;
  try {
    const parsed = new URL(trimmed);
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") return null;
    const host = parsed.hostname.toLowerCase();
    const isLoopback = host === "127.0.0.1" || host === "localhost" || host === "::1" || host === "[::1]";
    if (!isLoopback) return null;
    return `${parsed.origin}${parsed.pathname.replace(/\/+$/, "")}`;
  } catch {
    return null;
  }
}

export function loadLocalAiConfig(): LocalAiConfig {
  try {
    return {
      enabled: localStorage.getItem(LOCAL_AI_KEYS.enabled) === "true",
      endpoint: localStorage.getItem(LOCAL_AI_KEYS.endpoint) || DEFAULT_LOCAL_AI_CONFIG.endpoint,
      model: localStorage.getItem(LOCAL_AI_KEYS.model) || DEFAULT_LOCAL_AI_CONFIG.model,
      cooldownMinutes: clampLocalAiCooldownMinutes(
        Number(localStorage.getItem(LOCAL_AI_KEYS.cooldownMin) || DEFAULT_LOCAL_AI_CONFIG.cooldownMinutes),
      ),
    };
  } catch {
    return { ...DEFAULT_LOCAL_AI_CONFIG };
  }
}

export interface LocalAiGuardInput {
  enabled: boolean;
  isFullscreen: boolean;
  isGamingMode: boolean;
  isEcoProfile: boolean;
  lastRunAtMs: number;
  nowMs: number;
  cooldownMinutes: number;
}

export function canRunLocalAiAdvisor(input: LocalAiGuardInput): boolean {
  if (!input.enabled) return false;
  if (input.isFullscreen || input.isGamingMode || input.isEcoProfile) return false;
  const intervalMs = clampLocalAiCooldownMinutes(input.cooldownMinutes) * 60_000;
  if (input.lastRunAtMs > 0 && input.nowMs - input.lastRunAtMs < intervalMs) return false;
  return true;
}

export function parseLocalAiAdvice(rawContent: string, allowedEffects: readonly string[]): LocalAiAdvice | null {
  if (typeof rawContent !== "string" || !rawContent.trim()) return null;
  const cleaned = rawContent
    .trim()
    .replace(/^```(?:json)?\s*/i, "")
    .replace(/\s*```$/i, "")
    .trim();
  const start = cleaned.indexOf("{");
  const end = cleaned.lastIndexOf("}");
  if (start === -1 || end === -1 || end <= start) return null;

  try {
    const obj = JSON.parse(cleaned.slice(start, end + 1)) as Record<string, unknown>;
    const shouldNudge = Boolean(obj.shouldNudge);
    const rawMsg = typeof obj.nudgeMessage === "string" ? obj.nudgeMessage.trim().replace(/\s+/g, " ") : "";
    const nudgeMessage = shouldNudge && rawMsg ? rawMsg.slice(0, 72) : null;

    const allowMap = new Map<string, string>();
    for (const fx of allowedEffects) {
      const t = fx.trim();
      if (t) allowMap.set(t.toLowerCase(), t);
    }
    const rawFx = typeof obj.rgbEffect === "string" ? obj.rgbEffect.trim().toLowerCase() : "";
    const rgbEffect = rawFx && allowMap.has(rawFx) ? allowMap.get(rawFx)! : null;

    return {
      shouldNudge: Boolean(nudgeMessage),
      nudgeMessage,
      rgbEffect,
    };
  } catch {
    return null;
  }
}

export async function testLocalAiConnection(endpointRaw: string): Promise<{ ok: boolean; detail: string }> {
  const base = normalizeLoopbackEndpoint(endpointRaw);
  if (!base) return { ok: false, detail: "loopback-only" };
  const ctrl = new AbortController();
  const timer = window.setTimeout(() => ctrl.abort(), 5000);
  try {
    const resp = await fetch(`${base}/models`, { method: "GET", signal: ctrl.signal });
    if (!resp.ok) return { ok: false, detail: `HTTP ${resp.status}` };
    const data = (await resp.json().catch(() => null)) as { data?: { id?: string }[] } | null;
    const count = Array.isArray(data?.data) ? data.data.length : 0;
    return { ok: true, detail: count > 0 ? `${count} model(s)` : "reachable" };
  } catch {
    return { ok: false, detail: "unreachable" };
  } finally {
    window.clearTimeout(timer);
  }
}

export async function requestLocalAiAdvice(params: {
  config: LocalAiConfig;
  activity: ActivityName;
  openTasks: string[];
  allowedEffects: string[];
}): Promise<LocalAiAdvice | null> {
  const base = normalizeLoopbackEndpoint(params.config.endpoint);
  const model = params.config.model.trim();
  if (!base || !model) return null;

  const payload = {
    activity: params.activity,
    openTasks: params.openTasks.slice(0, 6).map((s) => s.trim().slice(0, 80)),
    allowedEffects: params.allowedEffects.filter(Boolean).slice(0, 12),
  };

  const ctrl = new AbortController();
  const timer = window.setTimeout(() => ctrl.abort(), 8000);
  try {
    const resp = await fetch(`${base}/chat/completions`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      signal: ctrl.signal,
      body: JSON.stringify({
        model,
        temperature: 0.2,
        max_tokens: 96,
        messages: [
          {
            role: "system",
            content:
              'You are a quiet desktop assistant. Respond ONLY with strict JSON: {"shouldNudge":boolean,"nudgeMessage":string|null,"rgbEffect":string|null}. Keep nudgeMessage under 65 chars. Only pick rgbEffect from allowedEffects or null.',
          },
          { role: "user", content: JSON.stringify(payload) },
        ],
      }),
    });
    if (!resp.ok) return null;
    const json = (await resp.json().catch(() => null)) as {
      choices?: { message?: { content?: string } }[];
    } | null;
    const content = json?.choices?.[0]?.message?.content ?? "";
    return parseLocalAiAdvice(content, params.allowedEffects);
  } catch {
    return null;
  } finally {
    window.clearTimeout(timer);
  }
}
