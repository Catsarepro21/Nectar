import { Check, Compass } from "lucide-react";
import { useT } from "../i18n";

export type TourSignalKind = "panel" | "slider" | "cc" | "shelf" | "dock" | "mode";

export interface TourStepDef {
  key: "panels" | "controlCenter" | "shelfDock" | "customize";
  signals?: readonly TourSignalKind[];
  need?: number;
}

export const TOUR_STEPS: TourStepDef[] = [
  { key: "panels", signals: ["panel"], need: 1 },
  { key: "controlCenter", signals: ["slider", "cc"], need: 1 },
  { key: "shelfDock", signals: ["shelf", "dock"], need: 1 },
  { key: "customize" },
];

export function stepMatchesSignal(step: TourStepDef | undefined, kind: string): boolean {
  return !!step?.signals?.includes(kind as TourSignalKind);
}

type ActionId = "control-center" | "settings";

interface NotchTourProps {
  step: number;
  done: boolean;
  legacyMode: boolean;
  onStep: (next: number) => void;
  onClose: () => void;
  onAction: (id: ActionId) => void;
}

const ACTIONS: Partial<Record<TourStepDef["key"], ActionId>> = {
  controlCenter: "control-center",
  customize: "settings",
};

export function NotchTour({ step, done, legacyMode, onStep, onClose, onAction }: NotchTourProps) {
  const t = useT();
  const current = TOUR_STEPS[step] ?? TOUR_STEPS[0];
  const last = step === TOUR_STEPS.length - 1;
  const action = ACTIONS[current.key];
  const tryIt = !!current.signals?.length;
  const copyKey = current.key === "panels" && legacyMode ? "panels.legacy" : current.key;

  return (
    <div className="tour-bar" onClick={(e) => e.stopPropagation()}>
      <div className="tour-head">
        <span className="tour-count">{step + 1}/{TOUR_STEPS.length}</span>
        <span className="tour-title">{t(`tour.${copyKey}.title`)}</span>
        {tryIt && done && (
          <span className="tour-tried" role="status">
            <Check size={11} strokeWidth={2.5} aria-hidden="true" />
            {t("tour.tried")}
          </span>
        )}
        <button type="button" className="tour-skip" onClick={onClose}>{t("tour.skip")}</button>
      </div>
      <p className="tour-text">{t(`tour.${copyKey}.text`)}</p>
      <div className="tour-foot">
        <span className="tour-dots" aria-hidden="true">
          {TOUR_STEPS.map((_, i) => (
            <i key={i} className={i === step ? "on" : ""} />
          ))}
        </span>
        {action && (
          <button type="button" className="tour-btn ghost" onClick={() => onAction(action)}>
            {t(`tour.${current.key}.action`)}
          </button>
        )}
        {step > 0 && (
          <button type="button" className="tour-btn ghost" onClick={() => onStep(step - 1)}>{t("common.back")}</button>
        )}
        <button
          type="button"
          className={`tour-btn${tryIt && done ? " ready" : ""}`}
          onClick={() => (last ? onClose() : onStep(step + 1))}
        >
          {last ? t("tour.done") : t("tour.next")}
        </button>
      </div>
    </div>
  );
}

interface NotchWelcomeStripProps {
  onStart: () => void;
  onDismiss: () => void;
}

export function NotchWelcomeStrip({ onStart, onDismiss }: NotchWelcomeStripProps) {
  const t = useT();

  return (
    <aside
      className="tour-bar tour-welcome-strip"
      aria-label={t("tour.welcome.title")}
      onClick={(e) => e.stopPropagation()}
    >
      <div className="tour-welcome-main">
        <span className="tour-icon tour-welcome-icon" aria-hidden="true">
          <Compass size={15} strokeWidth={2} />
        </span>
        <div className="tour-welcome-copy">
          <span className="tour-welcome-title">{t("tour.welcome.title")}</span>
          <span className="tour-welcome-subtitle">{t("tour.welcome.subtitle")}</span>
        </div>
      </div>
      <div className="tour-welcome-actions">
        <button type="button" className="tour-btn ghost tour-welcome-btn" onClick={onDismiss}>
          {t("tour.welcome.dismiss")}
        </button>
        <button type="button" className="tour-btn tour-welcome-btn" onClick={onStart}>
          {t("tour.welcome.start")}
        </button>
      </div>
    </aside>
  );
}
