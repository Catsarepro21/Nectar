import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";
import { openUrl } from "@tauri-apps/plugin-opener";
import {
  Bell,
  Cpu,
  ExternalLink,
  Fan,
  Gamepad2,
  KeyRound,
  Link2,
  Mail,
  MessageSquare,
  RefreshCw,
  Search,
  ShieldCheck,
  Sparkles,
  Trash2,
} from "lucide-react";
import { useEffect, useState } from "react";
import { useT } from "../i18n";
import {
  buildSignalRgbEffectUrl,
  buildSignalRgbViewUrl,
  parseSignalRgbFavorites,
  SIGNALRGB_FAVORITES_KEY,
  SIGNALRGB_VIEWS,
} from "../integrations/signalrgbUrls";
import { SettingRow } from "./SettingRow";
import { SettingSection } from "./SettingSection";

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
  const [bbEnabled, setBbEnabled] = useState(
    () => localStorage.getItem("nectar-int-bluebubbles-enabled") === "true",
  );
  const [bbUrl, setBbUrl] = useState(
    () => localStorage.getItem("nectar-int-bluebubbles-url") || "",
  );
  const [bbSecretInput, setBbSecretInput] = useState("");
  const [bbHasSecret, setBbHasSecret] = useState(false);
  const [bbStatus, setBbStatus] = useState<string | null>(null);
  const [bbTesting, setBbTesting] = useState(false);

  const [srgbEnabled, setSrgbEnabled] = useState(
    () => localStorage.getItem("nectar-int-signalrgb-enabled") === "true",
  );
  const [srgbUrl, setSrgbUrl] = useState(
    () =>
      localStorage.getItem("nectar-int-signalrgb-url") ||
      "http://127.0.0.1:16038",
  );
  const [srgbStatus, setSrgbStatus] = useState<SignalRgbStatus | null>(null);
  const [srgbChecking, setSrgbChecking] = useState(false);
  const [srgbQuickEffect, setSrgbQuickEffect] = useState("");
  const [srgbFavorites, setSrgbFavorites] = useState<string[]>(() =>
    parseSignalRgbFavorites(localStorage.getItem(SIGNALRGB_FAVORITES_KEY)),
  );
  const [winNotifEnabled, setWinNotifEnabled] = useState(
    () => localStorage.getItem("nectar-int-win-notif-enabled") === "true",
  );
  const [winNotifAccess, setWinNotifAccess] = useState<{
    status: string;
    message?: string | null;
  }>({
    status: "unspecified",
  });
  const [fcEnabled, setFcEnabled] = useState(
    () => localStorage.getItem("nectar-int-fancontrol-enabled") === "true",
  );
  const [fcExe, setFcExe] = useState(
    () => localStorage.getItem("nectar-fc-exe-path") || "",
  );
  const [fcStatus, setFcStatus] = useState<string | null>(null);
  const [hwEnabled, setHwEnabled] = useState(
    () => localStorage.getItem("nectar-int-hardware-enabled") === "true",
  );
  const [gmailEnabled, setGmailEnabled] = useState(
    () => localStorage.getItem("nectar-int-gmail-enabled") === "true",
  );
  const [gmailInterval, setGmailInterval] = useState(
    () => localStorage.getItem("nectar-int-gmail-interval") || "60",
  );
  const [gmailClientId, setGmailClientId] = useState("");
  const [gmailClientSecret, setGmailClientSecret] = useState("");
  const [gmailStatus, setGmailStatus] = useState<{
    connected: boolean;
    email?: string | null;
    message?: string | null;
  }>({
    connected: false,
  });
  const [gmailConnecting, setGmailConnecting] = useState(false);

  useEffect(() => {
    invoke<{ status: string; message?: string | null }>(
      "get_notification_access_status",
    )
      .then((st) => setWinNotifAccess(st))
      .catch(() => {});
    invoke<{
      connected: boolean;
      email?: string | null;
      message?: string | null;
    }>("gmail_status")
      .then((st) => setGmailStatus(st))
      .catch(() => {});
  }, []);

  const requestWinNotifPermission = async () => {
    try {
      const st = await invoke<{ status: string; message?: string | null }>(
        "request_notification_access",
      );
      setWinNotifAccess(st);
    } catch (e) {
      setWinNotifAccess({ status: "denied", message: String(e) });
    }
  };

  const checkFanControlProfiles = async () => {
    try {
      const list = await invoke<string[]>("list_fancontrol_profiles", {
        exePath: fcExe,
      });
      setFcStatus(
        list.length > 0
          ? `${list.length} profiles: ${list.slice(0, 3).join(", ")}`
          : t("integrations.fancontrol.noProfiles"),
      );
    } catch (e) {
      setFcStatus(String(e));
    }
  };

  const [searchEnabled, setSearchEnabled] = useState(
    () => localStorage.getItem("nectar-int-search-enabled") === "true",
  );
  const [adaptiveGaming, setAdaptiveGaming] = useState(
    () => localStorage.getItem("nectar-adaptive-gaming-enabled") !== "false",
  );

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
      const res = await invoke<{ ok: boolean; message: string }>(
        "bluebubbles_ping",
        {
          serverUrl: bbUrl,
        },
      );
      setBbStatus(
        res.ok
          ? `${t("integrations.connected")}: ${res.message}`
          : `${t("integrations.error")}: ${res.message}`,
      );
    } catch (e) {
      setBbStatus(String(e));
    } finally {
      setBbTesting(false);
    }
  };

  const checkSignalRgb = async () => {
    setSrgbChecking(true);
    try {
      const st = await invoke<SignalRgbStatus>("signalrgb_status", {
        baseUrl: srgbUrl,
      });
      setSrgbStatus(st);
    } catch (e) {
      setSrgbStatus({ state: "offline", message: String(e) });
    } finally {
      setSrgbChecking(false);
    }
  };

  const openSignalRgb = (url: string) => {
    invoke("signalrgb_open_url", { url }).catch(() => {
      void openUrl(url).catch(() => {});
    });
  };

  const applySignalRgbUrlEffect = () => {
    const url = buildSignalRgbEffectUrl(srgbQuickEffect);
    if (url) openSignalRgb(url);
  };

  const connectGmail = async () => {
    setGmailConnecting(true);
    try {
      const st = await invoke<{
        connected: boolean;
        email?: string | null;
        message?: string | null;
      }>("gmail_connect", {
        clientId: gmailClientId.trim(),
        clientSecret: gmailClientSecret.trim() || null,
      });
      setGmailStatus(st);
      if (st.connected) void emit("gmail-connection-changed").catch(() => {});
      setGmailClientId("");
      setGmailClientSecret("");
    } catch (e) {
      setGmailStatus({ connected: false, message: String(e) });
    } finally {
      setGmailConnecting(false);
    }
  };

  const disconnectGmail = async () => {
    try {
      await invoke("gmail_disconnect");
      setGmailStatus({
        connected: false,
        email: null,
        message: "Disconnected",
      });
      void emit("gmail-connection-changed").catch(() => {});
    } catch {
      setGmailStatus((prev) => ({
        ...prev,
        message: "Disconnect failed. Please try again.",
      }));
    }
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
      <SettingSection
        id="int-bluebubbles"
        title={t("integrations.bluebubbles.title")}
        defaultOpen
      >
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
                onChange={(e) => setBbUrl(e.target.value)}
                onBlur={(e) =>
                  saveIntSetting(
                    "nectar-int-bluebubbles-url",
                    e.target.value.trim(),
                  )
                }
                placeholder="https://your-server:1234"
              />
            </SettingRow>

            <SettingRow
              icon={KeyRound}
              label={t("integrations.bluebubbles.password")}
              desc={
                bbHasSecret
                  ? t("integrations.keyringStored")
                  : t("integrations.keyringHint")
              }
            >
              <div className="int-inline-controls">
                <input
                  type="password"
                  className="dock-folder-input"
                  value={bbSecretInput}
                  onChange={(e) => setBbSecretInput(e.target.value)}
                  placeholder={
                    bbHasSecret
                      ? "••••••••"
                      : t("integrations.passwordPlaceholder")
                  }
                  autoComplete="off"
                />
                <button
                  type="button"
                  className="agent-sound-btn"
                  onClick={() => void saveBbPassword()}
                >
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

      <SettingSection
        id="int-signalrgb"
        title={t("integrations.signalrgb.title")}
      >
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
                onChange={(e) => setSrgbUrl(e.target.value)}
                onBlur={(e) =>
                  saveIntSetting(
                    "nectar-int-signalrgb-url",
                    e.target.value.trim(),
                  )
                }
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
                  onClick={() => openSignalRgb("signalrgb://view/dashboard")}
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
                  onKeyDown={(e) => {
                    if (e.key === "Enter") applySignalRgbUrlEffect();
                  }}
                  placeholder="Neon Shift"
                />
                <button
                  type="button"
                  className="agent-sound-btn"
                  onClick={applySignalRgbUrlEffect}
                >
                  {t("integrations.apply")}
                </button>
                <button
                  type="button"
                  className="agent-sound-btn"
                  onClick={addSignalRgbFavorite}
                >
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
                      if (url) openSignalRgb(url);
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
                    onClick={() => openSignalRgb(buildSignalRgbViewUrl(view))}
                  >
                    /{view}
                  </button>
                ))}
              </div>
            </div>
          </>
        )}
      </SettingSection>

      <SettingSection
        id="int-win-notif"
        title={t("integrations.winNotif.title")}
      >
        <SettingRow
          icon={Bell}
          label={t("integrations.winNotif.enable")}
          desc={t("integrations.winNotif.desc")}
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

        {winNotifEnabled && (
          <SettingRow
            icon={ShieldCheck}
            label={t("integrations.winNotif.permission")}
            desc={
              winNotifAccess.message ||
              `${t("integrations.status")}: ${winNotifAccess.status}`
            }
            divider={false}
          >
            <button
              type="button"
              className="agent-sound-btn"
              onClick={() => void requestWinNotifPermission()}
            >
              {t("nc.grantPermission")}
            </button>
          </SettingRow>
        )}
      </SettingSection>

      <SettingSection id="int-fancontrol" title="FanControl">
        <SettingRow
          icon={Fan}
          label={t("integrations.fancontrol.enable")}
          desc={t("integrations.fancontrol.desc")}
        >
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={fcEnabled}
              onChange={() => {
                const next = !fcEnabled;
                setFcEnabled(next);
                saveIntSetting("nectar-int-fancontrol-enabled", String(next));
              }}
            />
            <span className="slider"></span>
          </label>
        </SettingRow>

        {fcEnabled && (
          <SettingRow
            icon={Link2}
            label={t("integrations.fancontrol.exePath")}
            desc={fcStatus || t("integrations.fancontrol.exeDesc")}
            divider={false}
          >
            <div className="int-inline-controls">
              <input
                type="text"
                className="dock-folder-input int-url-input"
                value={fcExe}
                onChange={(e) => {
                  setFcExe(e.target.value);
                  saveIntSetting("nectar-fc-exe-path", e.target.value.trim());
                }}
                placeholder="C:\Program Files\FanControl\FanControl.exe"
              />
              <button
                type="button"
                className="agent-sound-btn"
                onClick={() => void checkFanControlProfiles()}
              >
                {t("integrations.check")}
              </button>
            </div>
          </SettingRow>
        )}
      </SettingSection>

      <SettingSection id="int-hardware" title={t("hw.title")}>
        <SettingRow
          icon={Cpu}
          label={t("hw.enable")}
          desc={t("hw.desc")}
          divider={false}
        >
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={hwEnabled}
              onChange={() => {
                const next = !hwEnabled;
                setHwEnabled(next);
                saveIntSetting("nectar-int-hardware-enabled", String(next));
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

      <SettingSection id="int-gmail" title="Gmail (OAuth2 PKCE)">
        <SettingRow
          icon={Mail}
          label="Enable Gmail Notifications"
          desc="Read-only inbox & verification code sync via Google OAuth2 PKCE. Credentials stay in Windows Credential Manager."
        >
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={gmailEnabled}
              onChange={() => {
                const next = !gmailEnabled;
                setGmailEnabled(next);
                saveIntSetting("nectar-int-gmail-enabled", String(next));
              }}
            />
            <span className="slider"></span>
          </label>
        </SettingRow>

        {gmailEnabled && (
          <>
            <SettingRow
              icon={KeyRound}
              label="Google OAuth Client ID"
              desc={
                gmailStatus.connected
                  ? `Connected as ${gmailStatus.email || "Gmail account"}`
                  : gmailStatus.message ||
                    "Create a Desktop App OAuth2 client in Google Cloud Console with gmail.readonly scope."
              }
            >
              <div className="int-inline-controls">
                {!gmailStatus.connected && (
                  <>
                    <input
                      type="text"
                      className="dock-folder-input"
                      value={gmailClientId}
                      onChange={(e) => setGmailClientId(e.target.value)}
                      placeholder="...apps.googleusercontent.com"
                    />
                    <input
                      type="password"
                      className="dock-folder-input"
                      value={gmailClientSecret}
                      onChange={(e) => setGmailClientSecret(e.target.value)}
                      placeholder="Client secret (optional)"
                    />
                    <button
                      type="button"
                      className="agent-sound-btn"
                      disabled={gmailConnecting || !gmailClientId.trim()}
                      onClick={() => void connectGmail()}
                    >
                      {gmailConnecting ? "Connecting…" : "Connect"}
                    </button>
                  </>
                )}
                {gmailStatus.connected && (
                  <button
                    type="button"
                    className="agent-sound-btn"
                    onClick={() => void disconnectGmail()}
                  >
                    Disconnect
                  </button>
                )}
              </div>
            </SettingRow>

            <SettingRow
              icon={RefreshCw}
              label="Sync Interval"
              desc="How often Nectar checks recent inbox metadata when visible."
              divider={false}
            >
              <select
                className="dock-folder-input"
                value={gmailInterval}
                onChange={(e) => {
                  setGmailInterval(e.target.value);
                  saveIntSetting("nectar-int-gmail-interval", e.target.value);
                }}
              >
                <option value="30">30s</option>
                <option value="60">60s</option>
                <option value="120">2m</option>
                <option value="300">5m</option>
              </select>
            </SettingRow>
          </>
        )}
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
