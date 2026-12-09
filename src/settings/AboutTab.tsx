import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";
import { openUrl } from "@tauri-apps/plugin-opener";
import { Compass, Download, FileDown, RotateCcw, Upload } from "lucide-react";
import { useEffect, useRef, useState } from "react";
import { useT } from "../i18n";
import { SettingRow } from "./SettingRow";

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
  exportStatus,
  importStatus,
  handleExportSettings,
  handleImportSettings,
  resetStatus,
  handleResetSettings,
}: AboutTabProps) {
  const t = useT();

  type ForkRelease = {
    currentBuild: string | null;
    latestBuild: string | null;
    status: "no-release" | "available" | "up-to-date" | "unknown-build";
    releaseUrl: string;
  };
  const [buildId, setBuildId] = useState<string | null>(null);
  const [release, setRelease] = useState<ForkRelease | null>(null);
  const [checking, setChecking] = useState(false);
  const [checkError, setCheckError] = useState(false);
  const alive = useRef(false);
  const inFlight = useRef(false);
  useEffect(() => {
    alive.current = true;
    invoke<string | null>("fork_current_build")
      .then((id) => {
        if (alive.current) setBuildId(id);
      })
      .catch(() => {});
    return () => {
      alive.current = false;
    };
  }, []);
  const checkRelease = async () => {
    if (inFlight.current) return;
    inFlight.current = true;
    setChecking(true);
    setCheckError(false);
    setRelease(null);
    try {
      const result = await invoke<ForkRelease>("check_fork_release");
      if (alive.current) setRelease(result);
    } catch {
      if (alive.current) setCheckError(true);
    } finally {
      inFlight.current = false;
      if (alive.current) setChecking(false);
    }
  };
  const openRelease = async () => {
    const id = release?.latestBuild;
    if (!id || !/^[1-9][0-9]{0,19}$/.test(id)) return;
    try {
      await openUrl(
        `https://github.com/Catsarepro21/Nectar/releases/tag/nectar-dev-${id}`,
      );
    } catch {
      setBuildLinkError(true);
    }
  };
  const [buildLinkError, setBuildLinkError] = useState(false);
  const openBuilds = async () => {
    setBuildLinkError(false);
    try {
      await openUrl("https://github.com/Catsarepro21/Nectar/actions");
    } catch {
      setBuildLinkError(true);
    }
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
    resetStatus === "confirm"
      ? t("about.reset.confirm.desc")
      : t("about.reset.desc");

  return (
    <div className="about-tab-container">
      <div className="about-header">
        <img src="/nectar.png" className="about-logo" alt="Nectar Logo" />
        <h1 className="about-title">Nectar Dev</h1>
        <p className="about-version">
          {t("about.version", { version: appVersion || "—" })}
          {buildId ? ` · Build ${buildId}` : ""}
        </p>
        <button type="button" className="update-pill" onClick={openBuilds}>
          {t("fork.builds")}
        </button>
      </div>

      <div className="setting-group-label">{t("about.updates.group")}</div>
      <div className="setting-group">
        <SettingRow
          icon={Download}
          label={
            checking ? t("about.update.checking") : t("about.update.check")
          }
          desc={t("fork.update.desc")}
          action
          onClick={() => void checkRelease()}
        />
        {release && (
          <div style={{ padding: "8px 14px", fontSize: 12 }} role="status">
            {t(`fork.update.${release.status}`)}
            {(release.status === "available" ||
              release.status === "unknown-build") && (
              <button
                type="button"
                className="update-pill"
                onClick={() => void openRelease()}
              >
                {t("fork.update.download")}
              </button>
            )}
          </div>
        )}
        {checkError && (
          <p role="alert" style={{ padding: "8px 14px" }}>
            {t("fork.update.error")}
          </p>
        )}
        <SettingRow
          icon={Download}
          label={t("fork.builds")}
          desc={t("fork.builds.desc")}
          action
          divider={false}
          onClick={openBuilds}
        />
      </div>
      {buildLinkError && <p role="alert">{t("fork.builds.error")}</p>}

      <div className="setting-group-label setting-group-label--spaced">
        {t("about.data.group")}
      </div>
      <div className="setting-group">
        <SettingRow
          icon={Compass}
          label={t("about.tour")}
          desc={t("about.tour.desc")}
          action
          onClick={() => emit("start-tour")}
        />
        <SettingRow
          icon={FileDown}
          label={getExportLabel()}
          desc={t("about.export.desc")}
          action
          onClick={handleExportSettings}
        />
        <SettingRow
          icon={Upload}
          label={getImportLabel()}
          desc={t("about.import.desc")}
          action
          onClick={handleImportSettings}
        />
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
        <SettingRow
          icon={Compass}
          label={t("fork.portable")}
          desc={t("fork.portable.desc")}
          divider={false}
        />
      </div>

      <div className="about-footer">
        <p>{t("about.footer")}</p>
      </div>
    </div>
  );
}
