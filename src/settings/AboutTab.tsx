import { emit } from "@tauri-apps/api/event";
import { Compass, Download, FileDown, Upload, RotateCcw, RefreshCw, ArrowUpCircle } from "lucide-react";
import { openUrl } from "@tauri-apps/plugin-opener";
import { useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { SettingRow } from "./SettingRow";
import { LocalSourceBuilderCard } from "./LocalSourceBuilderCard";
import { useT } from "../i18n";

interface AboutTabProps {
  appVersion: string;
  autoUpdate: boolean;
  toggleAutoUpdate: () => void;
  prereleaseChannel: boolean;
  togglePrereleaseChannel: () => void;
  updateStatus: string;
  updateVersion: string;
  checkForUpdates: () => void;
  installUpdate: () => void;
  exportStatus: string;
  importStatus: string;
  handleExportSettings: () => void;
  handleImportSettings: () => void;
  resetStatus: string;
  handleResetSettings: () => void;
  uninstallStatus: string;
  uninstallError?: string;
  handleUninstallNectar: () => void;
}

export function AboutTab({
  appVersion,
  updateStatus,
  updateVersion,
  checkForUpdates,
  exportStatus,
  importStatus,
  handleExportSettings,
  handleImportSettings,
  resetStatus,
  handleResetSettings,
}: AboutTabProps) {
  const t = useT();

  const [buildId, setBuildId] = useState<string | null>(null);
  const [oneClickBusy, setOneClickBusy] = useState(false);
  const [oneClickMessage, setOneClickMessage] = useState<string | null>(null);
  useEffect(() => {
    let alive = true;
    void invoke<string | null>("fork_current_build").then(id => {
      if (alive) setBuildId(id);
    }).catch(() => {});
    return () => { alive = false; };
  }, []);

  const [buildLinkError, setBuildLinkError] = useState(false);
  const openBuilds = async () => {
    setBuildLinkError(false);
    try {
      await openUrl("https://github.com/Catsarepro21/Nectar/actions/workflows/windows-dev.yml?query=branch%3Anectar-rc-integration+is%3Asuccess");
    } catch {
      setBuildLinkError(true);
    }
  };

  const handleOneClickUpdate = async () => {
    if (oneClickBusy) return;
    setOneClickBusy(true);
    setOneClickMessage(null);
    try {
      if (!updateVersion) {
        checkForUpdates();
      }
      await invoke("install_update");
      setOneClickMessage(t("about.update.installing"));
    } catch (err) {
      setOneClickMessage(String(err || t("about.update.error")));
    } finally {
      setOneClickBusy(false);
    }
  };

  const getOneClickLabel = () => {
    if (oneClickBusy || updateStatus === "downloading" || updateStatus === "installing") {
      return updateStatus === "installing" ? t("about.update.installing") : t("about.update.downloading");
    }
    if (updateVersion) {
      return t("about.pill.update", { version: updateVersion });
    }
    return t("about.update.check");
  };

  const getOneClickDesc = () => {
    if (oneClickMessage) return oneClickMessage;
    if (updateVersion) return t("about.update.available.desc");
    return t("about.update.current", { version: appVersion || "—" });
  };

  const getExportLabel = () => {
    if (exportStatus === "exporting") return t("about.export.working");
    if (exportStatus === "success") return t("about.export.done");
    return t("about.export");
  };

  const getImportLabel = () => {
    if (importStatus === "importing") return t("about.import.working");
    if (importStatus === "success") return t("about.import.done");
    return t("about.import");
  };

  const getResetLabel = () => {
    if (resetStatus === "resetting") return t("about.reset.working");
    if (resetStatus === "confirm") return t("about.confirmAgain");
    return t("about.reset");
  };

  const getResetDesc = () =>
    resetStatus === "confirm" ? t("about.reset.confirm.desc") : t("about.reset.desc");

  return (
    <div className="about-tab-container">
      <div className="about-header">
        <img src="/nectar.png" className="about-logo" alt="Nectar Logo" />
        <h1 className="about-title">Nectar Dev</h1>
        <p className="about-version">{t("about.version", { version: appVersion || "—" })}{buildId ? ` · Build ${buildId}` : ""}</p>
      </div>

      <div className="setting-group-label">{t("about.updates.group")}</div>
      <div className="setting-group">
        <SettingRow
          icon={updateVersion ? ArrowUpCircle : RefreshCw}
          label={getOneClickLabel()}
          desc={getOneClickDesc()}
          action
          onClick={() => void handleOneClickUpdate()}
        />
        <SettingRow icon={Download} label={t("fork.builds")} desc={t("fork.builds.desc")} action divider={false} onClick={openBuilds} />
      </div>
      {buildLinkError && <p role="alert">{t("fork.builds.error")}</p>}

      <LocalSourceBuilderCard />

      <div className="setting-group-label setting-group-label--spaced">
        {t("about.data.group")}
      </div>
      <div className="setting-group">
        <SettingRow icon={Compass} label={t("about.tour")} desc={t("about.tour.desc")} action onClick={() => emit("start-tour")} />
        <SettingRow icon={FileDown} label={getExportLabel()} desc={t("about.export.desc")} action onClick={handleExportSettings} />
        <SettingRow icon={Upload} label={getImportLabel()} desc={t("about.import.desc")} action onClick={handleImportSettings} />
        <SettingRow
          icon={RotateCcw}
          label={getResetLabel()}
          desc={getResetDesc()}
          action
          divider={false}
          danger={resetStatus === "confirm"}
          onClick={handleResetSettings}
        />
      </div>

      <div className="setting-group-label setting-group-label--spaced">
        {t("fork.portable")}
      </div>
      <div className="setting-group">
        <SettingRow icon={Compass} label={t("fork.portable")} desc={t("fork.portable.desc")} divider={false} />
      </div>

      <div className="about-footer">
        <p>{t("about.footer")}</p>
      </div>
    </div>
  );
}
