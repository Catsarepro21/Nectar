import { invoke } from "@tauri-apps/api/core";
import { openUrl } from "@tauri-apps/plugin-opener";
import { Fan, Sparkles, Zap } from "lucide-react";
import { useEffect, useState } from "react";
import { useT } from "../i18n";
import { buildSignalRgbViewUrl } from "../integrations/signalrgbUrls";

interface PowerPlan {
  guid: string;
  name: string;
  active: boolean;
}

interface ControlCenterQuickActionsProps {
  fanControlEnabled: boolean;
  fanControlExe: string;
  srgbEnabled: boolean;
}

export function ControlCenterQuickActions({
  fanControlEnabled,
  fanControlExe,
  srgbEnabled,
}: ControlCenterQuickActionsProps) {
  const t = useT();
  const [profiles, setProfiles] = useState<string[]>([]);
  const [activeProfile, setActiveProfile] = useState<string | null>(null);
  const [plans, setPlans] = useState<PowerPlan[]>([]);
  const [feedback, setFeedback] = useState<string | null>(null);

  useEffect(() => {
    let mounted = true;
    invoke<PowerPlan[]>("list_power_plans")
      .then((res) => {
        if (mounted && Array.isArray(res)) setPlans(res);
      })
      .catch(() => {});

    if (fanControlEnabled && fanControlExe.trim()) {
      invoke<string[]>("list_fancontrol_profiles", { exePath: fanControlExe })
        .then((res) => {
          if (mounted && Array.isArray(res)) setProfiles(res);
        })
        .catch(() => {});
    }
    return () => {
      mounted = false;
    };
  }, [fanControlEnabled, fanControlExe]);

  const applyFanProfile = async (profile: string) => {
    try {
      await invoke("switch_fancontrol_profile", {
        exePath: fanControlExe,
        profileName: profile,
      });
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

  return (
    <div
      role="application"
      onKeyDown={(e) => e.stopPropagation()}
      className="qa-strip"
      onClick={(e) => e.stopPropagation()}
    >
      {fanControlEnabled && profiles.length > 0 && (
        <div className="qa-group">
          <span className="qa-label">
            <Fan size={11} /> FanControl
          </span>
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
          <span className="qa-label">
            <Zap size={11} /> {t("qa.powerPlans")}
          </span>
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
        <div className="qa-group">
          <span className="qa-label">
            <Sparkles size={11} /> SignalRGB
          </span>
          <div className="qa-chips">
            <button
              type="button"
              className="ns-chip"
              onClick={() =>
                void openUrl(buildSignalRgbViewUrl("dashboard")).catch(() => {})
              }
            >
              Dashboard
            </button>
            <button
              type="button"
              className="ns-chip"
              onClick={() =>
                void openUrl(buildSignalRgbViewUrl("devices")).catch(() => {})
              }
            >
              Devices
            </button>
          </div>
        </div>
      )}

      {feedback && <div className="qa-feedback">{feedback}</div>}
    </div>
  );
}
