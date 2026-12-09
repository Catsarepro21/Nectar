import { useCallback, useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { openUrl } from "@tauri-apps/plugin-opener";
import {
  Fan,
  Zap,
  Sparkles,
  Power,
  SkipBack,
  SkipForward,
  Shuffle,
  RefreshCw,
} from "lucide-react";
import {
  buildSignalRgbEffectUrl,
  buildSignalRgbViewUrl,
  parseSignalRgbFavorites,
  SIGNALRGB_FAVORITES_KEY,
  SIGNALRGB_VIEWS,
} from "../integrations/signalrgbUrls";
import { useT } from "../i18n";

interface PowerPlan {
  guid: string;
  name: string;
  active: boolean;
}

interface SignalRgbStatus {
  state: "connected" | "pro_required" | "offline";
  effect_name?: string | null;
  enabled?: boolean | null;
  brightness?: number | null;
  message?: string | null;
}

interface ControlCenterQuickActionsProps {
  fanControlEnabled: boolean;
  fanControlExe: string;
  srgbEnabled: boolean;
  srgbUrl: string;
  paused?: boolean;
}

export function ControlCenterQuickActions({
  fanControlEnabled,
  fanControlExe,
  srgbEnabled,
  srgbUrl,
  paused = false,
}: ControlCenterQuickActionsProps) {
  const t = useT();
  const [profiles, setProfiles] = useState<string[]>([]);
  const [activeProfile, setActiveProfile] = useState<string | null>(null);
  const [plans, setPlans] = useState<PowerPlan[]>([]);
  const [srgbStatus, setSrgbStatus] = useState<SignalRgbStatus | null>(null);
  const [srgbLoading, setSrgbLoading] = useState(false);
  const [feedback, setFeedback] = useState<string | null>(null);
  const favorites = parseSignalRgbFavorites(localStorage.getItem(SIGNALRGB_FAVORITES_KEY));

  useEffect(() => {
    let mounted = true;
    invoke<PowerPlan[]>("list_power_plans")
      .then((res) => { if (mounted && Array.isArray(res)) setPlans(res); })
      .catch(() => {});

    if (fanControlEnabled && fanControlExe.trim()) {
      invoke<string[]>("list_fancontrol_profiles", { exePath: fanControlExe })
        .then((res) => { if (mounted && Array.isArray(res)) setProfiles(res); })
        .catch(() => {});
    }
    return () => { mounted = false; };
  }, [fanControlEnabled, fanControlExe]);

  const refreshSrgb = useCallback(async () => {
    if (!srgbEnabled || paused) return;
    setSrgbLoading(true);
    try {
      const st = await invoke<SignalRgbStatus>("signalrgb_status", { baseUrl: srgbUrl });
      setSrgbStatus(st);
    } catch (e) {
      setSrgbStatus({ state: "offline", message: String(e) });
    } finally {
      setSrgbLoading(false);
    }
  }, [srgbEnabled, srgbUrl, paused]);

  // On-demand SignalRGB status fetch when panel opens (zero continuous REST polling).
  useEffect(() => {
    if (!srgbEnabled || paused) return;
    void refreshSrgb();
  }, [srgbEnabled, paused, refreshSrgb]);

  const applyFanProfile = async (profile: string) => {
    try {
      await invoke("switch_fancontrol_profile", { exePath: fanControlExe, profileName: profile });
      setActiveProfile(profile);
      setFeedback(profile.replace(/\.json$/i, ""));
    } catch (e) {
      setFeedback(String(e));
    }
  };

  const activatePlan = async (guid: string) => {
    try {
      await invoke("set_power_plan", { guid });
      setPlans((prev) => prev.map((p) => ({ ...p, active: p.guid === guid })));
    } catch (e) {
      setFeedback(String(e));
    }
  };

  const runSrgbAction = async (action: "previous" | "next" | "shuffle") => {
    try {
      await invoke("signalrgb_action", { baseUrl: srgbUrl, action });
      await refreshSrgb();
    } catch {}
  };

  const toggleSrgbCanvas = async () => {
    const next = !(srgbStatus?.enabled ?? true);
    try {
      await invoke("signalrgb_set_enabled", { baseUrl: srgbUrl, enabled: next });
      setSrgbStatus((prev) => (prev ? { ...prev, enabled: next } : prev));
    } catch {}
  };

  const openSignalRgb = (url: string) => {
    invoke("signalrgb_open_url", { url }).catch(() => {
      void openUrl(url).catch(() => {});
    });
  };

  const applyFavoriteEffect = (name: string) => {
    const url = buildSignalRgbEffectUrl(name);
    if (url) openSignalRgb(url);
  };

  return (
    <div className="qa-strip" onClick={(e) => e.stopPropagation()}>
      {fanControlEnabled && profiles.length > 0 && (
        <div className="qa-group">
          <span className="qa-label"><Fan size={11} /> FanControl</span>
          <div className="qa-chips">
            {profiles.slice(0, 4).map((prof) => {
              const label = prof.replace(/\.json$/i, "");
              return (
                <button
                  key={prof}
                  type="button"
                  className={`ns-chip${activeProfile === prof ? " ns-chip--active" : ""}`}
                  onClick={() => void applyFanProfile(prof)}
                  title={prof}
                >
                  {label}
                </button>
              );
            })}
          </div>
        </div>
      )}

      {plans.length > 0 && (
        <div className="qa-group">
          <span className="qa-label"><Zap size={11} /> {t("qa.powerPlans")}</span>
          <div className="qa-chips">
            {plans.slice(0, 3).map((plan) => (
              <button
                key={plan.guid}
                type="button"
                className={`ns-chip${plan.active ? " ns-chip--active" : ""}`}
                onClick={() => void activatePlan(plan.guid)}
                title={plan.name}
              >
                {plan.name}
              </button>
            ))}
          </div>
        </div>
      )}

      {srgbEnabled && (
        <div className="qa-srgb-card ni-card">
          <div className="ni-card-head">
            <span className="ni-card-title">
              <Sparkles size={12} />
              SignalRGB
              <span className={`ni-dot ni-dot--${srgbStatus?.state ?? "offline"}`} />
            </span>
            <div className="ni-srgb-controls">
              {SIGNALRGB_VIEWS.slice(0, 3).map((view) => (
                <button
                  key={view}
                  type="button"
                  className="ni-view-chip"
                  onClick={() => openSignalRgb(buildSignalRgbViewUrl(view))}
                  title={`signalrgb://view/${view}`}
                >
                  {view}
                </button>
              ))}
              <button
                type="button"
                className="clip-icon-btn"
                disabled={srgbLoading || paused}
                onClick={() => void refreshSrgb()}
                title={t("integrations.refresh")}
                aria-label={t("integrations.refresh")}
              >
                <RefreshCw size={10} />
              </button>
            </div>
          </div>

          <div className="ni-srgb-row">
            <span className="ni-srgb-effect">
              {srgbStatus?.state === "connected"
                ? srgbStatus.effect_name || t("integrations.connected")
                : srgbStatus?.state === "pro_required"
                  ? t("integrations.signalrgb.freeTier")
                  : t("integrations.offline")}
            </span>
            {srgbStatus?.state === "connected" && (
              <div className="ni-srgb-controls">
                <button
                  type="button"
                  className="clip-icon-btn"
                  onClick={() => void toggleSrgbCanvas()}
                  title={t("integrations.signalrgb.toggle")}
                  aria-label={t("integrations.signalrgb.toggle")}
                >
                  <Power size={11} />
                </button>
                <button
                  type="button"
                  className="clip-icon-btn"
                  onClick={() => void runSrgbAction("previous")}
                  title={t("integrations.signalrgb.prev")}
                  aria-label={t("integrations.signalrgb.prev")}
                >
                  <SkipBack size={11} />
                </button>
                <button
                  type="button"
                  className="clip-icon-btn"
                  onClick={() => void runSrgbAction("next")}
                  title={t("integrations.signalrgb.next")}
                  aria-label={t("integrations.signalrgb.next")}
                >
                  <SkipForward size={11} />
                </button>
                <button
                  type="button"
                  className="clip-icon-btn"
                  onClick={() => void runSrgbAction("shuffle")}
                  title={t("integrations.signalrgb.shuffle")}
                  aria-label={t("integrations.signalrgb.shuffle")}
                >
                  <Shuffle size={11} />
                </button>
              </div>
            )}
          </div>

          <div className="ni-fav-row">
            {favorites.slice(0, 4).map((name) => (
              <button
                key={name}
                type="button"
                className="ns-chip"
                onClick={() => applyFavoriteEffect(name)}
                title={`signalrgb://effect/apply/${name}`}
              >
                {name}
              </button>
            ))}
          </div>
        </div>
      )}

      {feedback && <div className="qa-feedback">{feedback}</div>}
    </div>
  );
}
