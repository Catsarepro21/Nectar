import { useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";
import { openUrl } from "@tauri-apps/plugin-opener";
import {
  MessageSquare,
  Sparkles,
  Search,
  Gamepad2,
  KeyRound,
  Link2,
  ShieldCheck,
  RefreshCw,
  ExternalLink,
  Trash2,
  Bell,
} from "lucide-react";
import {
  buildSignalRgbEffectUrl,
  buildSignalRgbViewUrl,
  parseSignalRgbFavorites,
  SIGNALRGB_FAVORITES_KEY,
  SIGNALRGB_VIEWS,
} from "../integrations/signalrgbUrls";
import { SettingRow } from "./SettingRow";
import { SettingSection } from "./SettingSection";
import { useT } from "../i18n";

interface SignalRgbStatus {
  state: "connected" | "pro_required" | "offline";
  effect_name?: string | null;
  enabled?: boolean | null;
  brightness?: number | null;
  message?: string | null;
}

function saveIntSetting(key: string, value: string) {
  localStorage.setItem(key, value);
  invoke("save_setting", { key, value }).catch(() => {});
  emit("settings-changed", { key, value }).catch(() => {});
}

export function IntegrationsTab() {
  const t = useT();

  // All third-party integrations are strictly disabled by default.
  const [bbEnabled, setBbEnabled] = useState(() => localStorage.getItem("nectar-int-bluebubbles-enabled") === "true");
  const [bbUrl, setBbUrl] = useState(() => localStorage.getItem("nectar-int-bluebubbles-url") || "");
  const [bbSecretInput, setBbSecretInput] = useState("");
  const [bbHasSecret, setBbHasSecret] = useState(false);
  const [bbStatus, setBbStatus] = useState<string | null>(null);
  const [bbTesting, setBbTesting] = useState(false);

  const [srgbEnabled, setSrgbEnabled] = useState(() => localStorage.getItem("nectar-int-signalrgb-enabled") === "true");
  const [srgbUrl, setSrgbUrl] = useState(() => localStorage.getItem("nectar-int-signalrgb-url") || "http://127.0.0.1:16038");
  const [srgbStatus, setSrgbStatus] = useState<SignalRgbStatus | null>(null);
  const [srgbChecking, setSrgbChecking] = useState(false);
  const [srgbQuickEffect, setSrgbQuickEffect] = useState("");
  const [srgbFavorites, setSrgbFavorites] = useState<string[]>(() =>
    parseSignalRgbFavorites(localStorage.getItem(SIGNALRGB_FAVORITES_KEY))
  );
  const [winNotifEnabled, setWinNotifEnabled] = useState(
    () => localStorage.getItem("nectar-int-win-notif-enabled") === "true"
  );

  const [searchEnabled, setSearchEnabled] = useState(() => localStorage.getItem("nectar-int-search-enabled") === "true");
  const [adaptiveGaming, setAdaptiveGaming] = useState(() => localStorage.getItem("nectar-adaptive-gaming-enabled") !== "false");

  useEffect(() => {
    invoke<boolean>("integration_has_secret", {
      service: "bluebubbles",
      account: bbUrl,
    })
      .then((has) => setBbHasSecret(Boolean(has)))
      .catch(() => setBbHasSecret(false));
  }, [bbUrl]);

  const saveBbPassword = async () => {
    const trimmed = bbSecretInput.trim();
    if (!trimmed || !bbUrl.trim()) return;
    try {
      await invoke("integration_set_secret", {
        service: "bluebubbles",
        account: bbUrl,
        secret: trimmed,
      });
      setBbSecretInput("");
      setBbHasSecret(true);
      setBbStatus(t("integrations.secretSaved"));
    } catch (e) {
      setBbStatus(String(e));
    }
  };

  const deleteBbPassword = async () => {
    try {
      await invoke("integration_delete_secret", {
        service: "bluebubbles",
        account: bbUrl,
      });
      setBbHasSecret(false);
      setBbStatus(t("integrations.secretCleared"));
    } catch (e) {
      setBbStatus(String(e));
    }
  };

  const testBlueBubbles = async () => {
    setBbTesting(true);
    setBbStatus(null);
    try {
      const res = await invoke<{ ok: boolean; message: string }>("bluebubbles_ping", {
        serverUrl: bbUrl,
      });
      setBbStatus(res.ok ? `${t("integrations.connected")}: ${res.message}` : `${t("integrations.error")}: ${res.message}`);
    } catch (e) {
      setBbStatus(String(e));
    } finally {
      setBbTesting(false);
    }
  };

  const checkSignalRgb = async () => {
    setSrgbChecking(true);
    try {
      const st = await invoke<SignalRgbStatus>("signalrgb_status", { baseUrl: srgbUrl });
      setSrgbStatus(st);
    } catch (e) {
      setSrgbStatus({ state: "offline", message: String(e) });
    } finally {
      setSrgbChecking(false);
    }
  };

  const applySignalRgbUrlEffect = () => {
    const url = buildSignalRgbEffectUrl(srgbQuickEffect);
    if (url) void openUrl(url).catch(() => {});
  };

  const addSignalRgbFavorite = () => {
    const trimmed = srgbQuickEffect.trim();
    if (!trimmed || srgbFavorites.includes(trimmed)) return;
    const next = [...srgbFavorites, trimmed].slice(0, 12);
    setSrgbFavorites(next);
    saveIntSetting(SIGNALRGB_FAVORITES_KEY, JSON.stringify(next));
    setSrgbQuickEffect("");
  };

  const removeSignalRgbFavorite = (name: string) => {
    const next = srgbFavorites.filter((f) => f !== name);
    setSrgbFavorites(next);
    saveIntSetting(SIGNALRGB_FAVORITES_KEY, JSON.stringify(next));
  };

  return (
    <>
      <SettingSection id="int-bluebubbles" title={t("integrations.bluebubbles.title")} defaultOpen>
        <SettingRow
          icon={MessageSquare}
          label={t("integrations.bluebubbles.enable")}
          desc={t("integrations.bluebubbles.desc")}
        >
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={bbEnabled}
              onChange={() => {
                const next = !bbEnabled;
                setBbEnabled(next);
                saveIntSetting("nectar-int-bluebubbles-enabled", String(next));
              }}
            />
            <span className="slider"></span>
          </label>
        </SettingRow>

        {bbEnabled && (
          <>
            <SettingRow
              icon={Link2}
              label={t("integrations.bluebubbles.serverUrl")}
              desc={t("integrations.bluebubbles.serverUrl.desc")}
            >
              <input
                type="url"
                className="dock-folder-input int-url-input"
                value={bbUrl}
                onChange={(e) => {
                  setBbUrl(e.target.value);
                  saveIntSetting("nectar-int-bluebubbles-url", e.target.value.trim());
                }}
                placeholder="https://your-server:1234"
              />
            </SettingRow>

            <SettingRow
              icon={KeyRound}
              label={t("integrations.bluebubbles.password")}
              desc={bbHasSecret ? t("integrations.keyringStored") : t("integrations.keyringHint")}
            >
              <div className="int-inline-controls">
                <input
                  type="password"
                  className="dock-folder-input"
                  value={bbSecretInput}
                  onChange={(e) => setBbSecretInput(e.target.value)}
                  placeholder={bbHasSecret ? "••••••••" : t("integrations.passwordPlaceholder")}
                  autoComplete="off"
                />
                <button type="button" className="agent-sound-btn" onClick={() => void saveBbPassword()}>
                  {t("integrations.save")}
                </button>
                {bbHasSecret && (
                  <button
                    type="button"
                    className="agent-sound-btn"
                    onClick={() => void deleteBbPassword()}
                    title={t("integrations.clearSecret")}
                  >
                    <Trash2 size={12} />
                  </button>
                )}
              </div>
            </SettingRow>

            <SettingRow
              icon={ShieldCheck}
              label={t("integrations.testConnection")}
              desc={bbStatus ?? t("integrations.bluebubbles.apiNote")}
              divider={false}
            >
              <button
                type="button"
                className="agent-sound-btn"
                disabled={bbTesting || !bbUrl.trim()}
                onClick={() => void testBlueBubbles()}
              >
                <RefreshCw size={12} />
                {t("integrations.test")}
              </button>
            </SettingRow>
          </>
        )}
      </SettingSection>

      <SettingSection id="int-signalrgb" title={t("integrations.signalrgb.title")}>
        <SettingRow
          icon={Sparkles}
          label={t("integrations.signalrgb.enable")}
          desc={t("integrations.signalrgb.desc")}
        >
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={srgbEnabled}
              onChange={() => {
                const next = !srgbEnabled;
                setSrgbEnabled(next);
                saveIntSetting("nectar-int-signalrgb-enabled", String(next));
              }}
            />
            <span className="slider"></span>
          </label>
        </SettingRow>

        {srgbEnabled && (
          <>
            <SettingRow
              icon={Link2}
              label={t("integrations.signalrgb.apiUrl")}
              desc={t("integrations.signalrgb.apiUrl.desc")}
            >
              <input
                type="url"
                className="dock-folder-input int-url-input"
                value={srgbUrl}
                onChange={(e) => {
                  setSrgbUrl(e.target.value);
                  saveIntSetting("nectar-int-signalrgb-url", e.target.value.trim());
                }}
                placeholder="http://127.0.0.1:16038"
              />
            </SettingRow>

            <SettingRow
              icon={RefreshCw}
              label={t("integrations.signalrgb.status")}
              desc={
                srgbStatus
                  ? srgbStatus.state === "connected"
                    ? `${t("integrations.connected")}${srgbStatus.effect_name ? ` — ${srgbStatus.effect_name}` : ""}`
                    : srgbStatus.message || srgbStatus.state
                  : t("integrations.signalrgb.statusDesc")
              }
            >
              <div className="int-inline-controls">
                <button
                  type="button"
                  className="agent-sound-btn"
                  disabled={srgbChecking}
                  onClick={() => void checkSignalRgb()}
                >
                  {t("integrations.check")}
                </button>
                <button
                  type="button"
                  className="agent-sound-btn"
                  onClick={() => void openUrl("signalrgb://view/dashboard").catch(() => {})}
                  title="signalrgb://view/dashboard"
                >
                  <ExternalLink size={12} />
                </button>
              </div>
            </SettingRow>

            <SettingRow
              icon={Sparkles}
              label={t("integrations.signalrgb.quickApply")}
              desc={t("integrations.signalrgb.quickApply.desc")}
              divider={false}
            >
              <div className="int-inline-controls">
                <input
                  type="text"
                  className="dock-folder-input"
                  value={srgbQuickEffect}
                  onChange={(e) => setSrgbQuickEffect(e.target.value)}
                  onKeyDown={(e) => { if (e.key === "Enter") applySignalRgbUrlEffect(); }}
                  placeholder="Neon Shift"
                />
                <button type="button" className="agent-sound-btn" onClick={applySignalRgbUrlEffect}>
                  {t("integrations.apply")}
                </button>
                <button type="button" className="agent-sound-btn" onClick={addSignalRgbFavorite}>
                  +
                </button>
              </div>
            </SettingRow>

            <div className="dock-folder-card">
              <div className="dock-folder-chips">
                {srgbFavorites.map((fav) => (
                  <button
                    key={fav}
                    type="button"
                    className="widget-preset-btn"
                    onClick={() => {
                      const url = buildSignalRgbEffectUrl(fav);
                      if (url) void openUrl(url).catch(() => {});
                    }}
                    onContextMenu={(e) => {
                      e.preventDefault();
                      removeSignalRgbFavorite(fav);
                    }}
                    title={`${fav} (right-click to remove)`}
                  >
                    {fav}
                  </button>
                ))}
                {SIGNALRGB_VIEWS.map((view) => (
                  <button
                    key={view}
                    type="button"
                    className="widget-preset-btn"
                    onClick={() => void openUrl(buildSignalRgbViewUrl(view)).catch(() => {})}
                  >
                    /{view}
                  </button>
                ))}
              </div>
            </div>
          </>
        )}
      </SettingSection>

      <SettingSection id="int-win-notif" title={t("integrations.winNotif.title")}>
        <SettingRow
          icon={Bell}
          label={t("integrations.winNotif.enable")}
          desc={t("integrations.winNotif.desc")}
          divider={false}
        >
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={winNotifEnabled}
              onChange={() => {
                const next = !winNotifEnabled;
                setWinNotifEnabled(next);
                saveIntSetting("nectar-int-win-notif-enabled", String(next));
              }}
            />
            <span className="slider"></span>
          </label>
        </SettingRow>
      </SettingSection>

      <SettingSection id="int-search" title={t("integrations.search.title")}>
        <SettingRow
          icon={Search}
          label={t("integrations.search.enable")}
          desc={t("integrations.search.desc")}
          divider={false}
        >
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={searchEnabled}
              onChange={() => {
                const next = !searchEnabled;
                setSearchEnabled(next);
                saveIntSetting("nectar-int-search-enabled", String(next));
              }}
            />
            <span className="slider"></span>
          </label>
        </SettingRow>
      </SettingSection>

      <SettingSection id="int-gaming" title={t("integrations.gaming.title")}>
        <SettingRow
          icon={Gamepad2}
          label={t("integrations.gaming.enable")}
          desc={t("integrations.gaming.desc")}
          divider={false}
        >
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={adaptiveGaming}
              onChange={() => {
                const next = !adaptiveGaming;
                setAdaptiveGaming(next);
                saveIntSetting("nectar-adaptive-gaming-enabled", String(next));
              }}
            />
            <span className="slider"></span>
          </label>
        </SettingRow>
      </SettingSection>
    </>
  );
}
