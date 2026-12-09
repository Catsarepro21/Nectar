import {
  DndContext,
  type DragEndEvent,
  DragOverlay,
  type DragStartEvent,
  PointerSensor,
  rectIntersection,
  useDraggable,
  useDroppable,
  useSensor,
  useSensors,
} from "@dnd-kit/core";
import {
  arrayMove,
  horizontalListSortingStrategy,
  SortableContext,
  useSortable,
} from "@dnd-kit/sortable";
import { CSS } from "@dnd-kit/utilities";
import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";
import {
  Activity,
  ArrowLeftRight,
  ArrowUpDown,
  BatteryFull,
  ChevronDown,
  ChevronUp,
  CloudSun,
  Cpu,
  HardDrive,
  MemoryStick,
  X,
} from "lucide-react";
import type { ComponentType, SVGProps } from "react";
import { useCallback, useEffect, useRef, useState } from "react";
import { useT } from "../i18n";

export interface WidgetConfig {
  left: string[];
  right: string[];
}

interface WidgetDef {
  id: string;
  icon: ComponentType<
    SVGProps<SVGSVGElement> & { size?: number; strokeWidth?: number }
  >;
  color: string;
}

const WIDGET_DEFS: WidgetDef[] = [
  { id: "weather", icon: CloudSun, color: "#60a5fa" },
  { id: "battery", icon: BatteryFull, color: "#4ade80" },
  { id: "cpu", icon: Cpu, color: "#f97316" },
  { id: "ram", icon: MemoryStick, color: "#a78bfa" },
  { id: "disk", icon: HardDrive, color: "#38bdf8" },
  { id: "net", icon: ArrowUpDown, color: "#2dd4bf" },
  { id: "ping", icon: Activity, color: "#facc15" },
];

const DEFAULT_CONFIG: WidgetConfig = {
  left: ["weather"],
  right: ["battery"],
};

const MAX_PER_ZONE = 2;

const WIDGET_LAYOUT_PRESETS: { id: string; config: WidgetConfig }[] = [
  { id: "default", config: { left: ["weather"], right: ["battery"] } },
  {
    id: "balanced",
    config: { left: ["weather", "cpu"], right: ["ram", "battery"] },
  },
  { id: "system", config: { left: ["cpu", "ram"], right: ["net", "disk"] } },
];

const METRIC_INTERVALS = [
  { value: 5000, key: "widgets.metrics.eco" },
  { value: 3000, key: "widgets.metrics.balanced" },
  { value: 1500, key: "widgets.metrics.fast" },
] as const;

const METRIC_THRESHOLDS = [70, 80, 90] as const;

function persistMetricSetting(key: string, value: string) {
  localStorage.setItem(key, value);
  invoke("save_setting", { key, value }).catch(() => {});
  emit("settings-changed", { key, value }).catch(() => {});
}

/* ── Draggable pool chip with click-to-place buttons ── */
function PoolChip({
  id,
  canAddLeft,
  canAddRight,
  onAdd,
}: {
  id: string;
  canAddLeft: boolean;
  canAddRight: boolean;
  onAdd: (id: string, side: "left" | "right") => void;
}) {
  const t = useT();
  const def = WIDGET_DEFS.find((w) => w.id === id)!;
  const { attributes, listeners, setNodeRef, isDragging } = useDraggable({
    id,
  });
  const Icon = def.icon;
  return (
    <div
      ref={setNodeRef}
      className={`widget-pill widget-pill--available ${isDragging ? "dragging" : ""}`}
    >
      <div className="widget-pill-drag-handle" {...listeners} {...attributes}>
        <Icon size={12} strokeWidth={2} style={{ color: def.color }} />
        <span>{t(`widgets.${def.id}`)}</span>
      </div>
      <div className="widget-pill-btns">
        {canAddLeft && (
          <button
            type="button"
            className="widget-pill-btn widget-pill-btn--add"
            title={t("widgets.addLeft")}
            aria-label={t("widgets.addLeft")}
            onClick={() => onAdd(id, "left")}
          >
            L
          </button>
        )}
        {canAddRight && (
          <button
            type="button"
            className="widget-pill-btn widget-pill-btn--add"
            title={t("widgets.addRight")}
            aria-label={t("widgets.addRight")}
            onClick={() => onAdd(id, "right")}
          >
            R
          </button>
        )}
      </div>
    </div>
  );
}

/* ── Sortable placed chip ── */
function SortablePlacedChip({
  id,
  idx,
  total,
  onSwap,
  onRemove,
  onMove,
}: {
  id: string;
  idx: number;
  total: number;
  onSwap: (id: string) => void;
  onRemove: (id: string) => void;
  onMove: (id: string, dir: -1 | 1) => void;
}) {
  const t = useT();
  const def = WIDGET_DEFS.find((w) => w.id === id)!;
  const {
    attributes,
    listeners,
    setNodeRef,
    transform,
    transition,
    isDragging,
  } = useSortable({ id });

  const style = {
    transform: CSS.Transform.toString(transform),
    transition,
    opacity: isDragging ? 0.4 : 1,
    zIndex: isDragging ? 50 : ("auto" as const),
  };

  const Icon = def.icon;

  return (
    <div
      ref={setNodeRef}
      style={style}
      className={`widget-pill widget-pill--placed ${isDragging ? "dragging" : ""}`}
    >
      <div {...attributes} {...listeners} className="widget-pill-drag-handle">
        <Icon size={12} strokeWidth={2} style={{ color: def.color }} />
        <span>{t(`widgets.${def.id}`)}</span>
      </div>
      <div className="widget-pill-btns">
        {idx > 0 && (
          <button
            type="button"
            className="widget-pill-btn"
            onClick={() => onMove(id, -1)}
          >
            <ChevronUp size={9} />
          </button>
        )}
        {idx < total - 1 && (
          <button
            type="button"
            className="widget-pill-btn"
            onClick={() => onMove(id, 1)}
          >
            <ChevronDown size={9} />
          </button>
        )}
        <button
          type="button"
          className="widget-pill-btn"
          title={t("widgets.swap")}
          onClick={() => onSwap(id)}
        >
          <ArrowLeftRight size={9} />
        </button>
        <button
          type="button"
          className="widget-pill-btn widget-pill-btn--x"
          title={t("widgets.remove")}
          onClick={() => onRemove(id)}
        >
          <X size={10} />
        </button>
      </div>
    </div>
  );
}

/* ── Droppable zone ── */
function DropZone({
  id,
  side,
  items,
  onSwap,
  onRemove,
  onMove,
}: {
  id: string;
  side: "left" | "right";
  items: string[];
  onSwap: (id: string) => void;
  onRemove: (id: string) => void;
  onMove: (id: string, dir: -1 | 1) => void;
}) {
  const t = useT();
  const { setNodeRef, isOver } = useDroppable({ id });
  return (
    <div
      ref={setNodeRef}
      className={`widget-config-zone ${isOver ? "widget-config-zone--over" : ""}`}
    >
      <span className="widget-config-side">
        {side === "left" ? t("widgets.left") : t("widgets.right")}
      </span>
      <div className="widget-config-chips">
        <SortableContext items={items} strategy={horizontalListSortingStrategy}>
          {items.length > 0 ? (
            items.map((itemId, i) => (
              <SortablePlacedChip
                key={itemId}
                id={itemId}
                idx={i}
                total={items.length}
                onSwap={onSwap}
                onRemove={onRemove}
                onMove={onMove}
              />
            ))
          ) : (
            <span className="widget-config-empty">{t("widgets.drop")}</span>
          )}
        </SortableContext>
      </div>
    </div>
  );
}

/* ── Main component ── */
interface StatusWidgetConfigProps {
  value: WidgetConfig;
  onChange: (config: WidgetConfig) => void;
  hasBattery?: boolean;
}

export function StatusWidgetConfig({
  value,
  onChange,
  hasBattery = true,
}: StatusWidgetConfigProps) {
  const t = useT();
  const availableDefs = hasBattery
    ? WIDGET_DEFS
    : WIDGET_DEFS.filter((w) => w.id !== "battery");

  const sanitize = (cfg: WidgetConfig): WidgetConfig =>
    hasBattery
      ? cfg
      : {
          left: cfg.left.filter((id) => id !== "battery"),
          right: cfg.right.filter((id) => id !== "battery"),
        };

  const [config, setConfig] = useState<WidgetConfig>(() =>
    sanitize(value || DEFAULT_CONFIG),
  );
  const [activeId, setActiveId] = useState<string | null>(null);
  const draggedFromZone = useRef<"left" | "right" | null>(null);
  const [metricInterval, setMetricInterval] = useState<number>(() => {
    const raw = Number(localStorage.getItem("nectar-metrics-interval"));
    return Number.isFinite(raw) && raw >= 1500 && raw <= 10000 ? raw : 3000;
  });
  const [metricThreshold, setMetricThreshold] = useState<number>(() => {
    const raw = Number(localStorage.getItem("nectar-metrics-warn-threshold"));
    return Number.isFinite(raw) && raw >= 50 && raw <= 95 ? raw : 80;
  });
  const [metricBars, setMetricBars] = useState<boolean>(
    () => localStorage.getItem("nectar-metrics-bars") !== "false",
  );

  const onChangeRef = useRef(onChange);
  onChangeRef.current = onChange;
  const sanitizeRef = useRef(sanitize);
  sanitizeRef.current = sanitize;

  useEffect(() => {
    const next = sanitizeRef.current(value || DEFAULT_CONFIG);
    setConfig(next);
    if (
      !hasBattery &&
      value &&
      (value.left.includes("battery") || value.right.includes("battery"))
    ) {
      onChangeRef.current(next);
    }
  }, [value, hasBattery]);

  const sensors = useSensors(
    useSensor(PointerSensor, { activationConstraint: { distance: 5 } }),
  );

  const allPlaced = new Set([...config.left, ...config.right]);
  const pool = availableDefs
    .filter((w) => !allPlaced.has(w.id))
    .map((w) => w.id);

  const emit = useCallback((next: WidgetConfig) => {
    setConfig(next);
    onChangeRef.current(next);
  }, []);

  const addToSide = (id: string, side: "left" | "right") => {
    if (config[side].length >= MAX_PER_ZONE || allPlaced.has(id)) return;
    emit({ ...config, [side]: [...config[side], id] });
  };

  const applyPreset = (presetCfg: WidgetConfig) => {
    emit(sanitize(presetCfg));
  };

  const remove = (id: string) => {
    emit({
      left: config.left.filter((x) => x !== id),
      right: config.right.filter((x) => x !== id),
    });
  };

  const swapSide = (id: string) => {
    if (config.left.includes(id)) {
      if (config.right.length >= MAX_PER_ZONE) return;
      emit({
        left: config.left.filter((x) => x !== id),
        right: [...config.right, id],
      });
    } else {
      if (config.left.length >= MAX_PER_ZONE) return;
      emit({
        right: config.right.filter((x) => x !== id),
        left: [...config.left, id],
      });
    }
  };

  const moveInSide = (id: string, dir: -1 | 1) => {
    for (const side of ["left", "right"] as const) {
      const arr = config[side];
      const idx = arr.indexOf(id);
      if (idx === -1) continue;
      const swap = idx + dir;
      if (swap < 0 || swap >= arr.length) return;
      emit({ ...config, [side]: arrayMove(arr, idx, swap) });
      return;
    }
  };

  const getZoneOf = useCallback(
    (itemId: string): "left" | "right" | "pool" | null => {
      if (config.left.includes(itemId)) return "left";
      if (config.right.includes(itemId)) return "right";
      if (pool.includes(itemId)) return "pool";
      return null;
    },
    [config.left, config.right, pool],
  );

  const handleDragStart = useCallback(
    (event: DragStartEvent) => {
      const id = event.active.id as string;
      setActiveId(id);
      const zone = getZoneOf(id);
      draggedFromZone.current =
        zone === "pool" ? null : (zone as "left" | "right" | null);
    },
    [getZoneOf],
  );

  const handleDragEnd = useCallback(
    (event: DragEndEvent) => {
      const { active, over } = event;
      setActiveId(null);
      if (!over) return;

      const itemId = active.id as string;
      const overId = over.id as string;
      const sourceZone = draggedFromZone.current;
      const isPoolItem = pool.includes(itemId);

      // Determine target zone
      let targetZone: "left" | "right" | null = null;
      if (overId === "zone-left" || overId === "zone-right") {
        targetZone = overId === "zone-left" ? "left" : "right";
      } else if (config.left.includes(overId)) {
        targetZone = "left";
      } else if (config.right.includes(overId)) {
        targetZone = "right";
      }

      // Pool item → add to zone
      if (isPoolItem && targetZone) {
        if (config[targetZone].length >= MAX_PER_ZONE) return;
        emit({ ...config, [targetZone]: [...config[targetZone], itemId] });
        return;
      }

      // Zone item → reorder or move
      if (sourceZone && targetZone) {
        if (sourceZone === targetZone) {
          // Reorder within zone
          const arr = config[sourceZone];
          const oldIdx = arr.indexOf(itemId);
          const newIdx = arr.indexOf(overId);
          if (oldIdx !== -1 && newIdx !== -1 && oldIdx !== newIdx) {
            emit({ ...config, [sourceZone]: arrayMove(arr, oldIdx, newIdx) });
          }
        } else {
          // Move between zones
          if (config[targetZone].length >= MAX_PER_ZONE) return;
          const newSource = config[sourceZone].filter((x) => x !== itemId);
          const targetArr = [...config[targetZone]];
          const insertIdx = targetArr.indexOf(overId);
          if (insertIdx >= 0) {
            targetArr.splice(insertIdx, 0, itemId);
          } else {
            targetArr.push(itemId);
          }
          emit({ ...config, [sourceZone]: newSource, [targetZone]: targetArr });
        }
        return;
      }

      // Pool item missed all zones — check pointer overlap for empty zones
      if (isPoolItem && !targetZone && active.rect.current.initial) {
        const rect = active.rect.current.initial;
        const delta = event.delta;
        const cx = rect.left + rect.width / 2 + delta.x;
        const cy = rect.top + rect.height / 2 + delta.y;

        for (const side of ["left", "right"] as const) {
          if (config[side].length >= MAX_PER_ZONE) continue;
          const el = document.getElementById(`zone-${side}`);
          if (!el) continue;
          const r = el.getBoundingClientRect();
          if (cx >= r.left && cx <= r.right && cy >= r.top && cy <= r.bottom) {
            emit({ ...config, [side]: [...config[side], itemId] });
            return;
          }
        }
      }
    },
    [config, pool, emit],
  );

  const activeDef = activeId
    ? WIDGET_DEFS.find((w) => w.id === activeId)
    : null;

  return (
    <DndContext
      sensors={sensors}
      collisionDetection={rectIntersection}
      onDragStart={handleDragStart}
      onDragEnd={handleDragEnd}
    >
      <div className="widget-config">
        <div className="widget-presets-bar">
          <span className="widget-presets-label">
            {t("widgets.presets.label")}
          </span>
          <div className="widget-presets-chips">
            {WIDGET_LAYOUT_PRESETS.map((preset) => (
              <button
                key={preset.id}
                type="button"
                className="widget-preset-btn"
                onClick={() => applyPreset(preset.config)}
              >
                {t(`widgets.presets.${preset.id}`)}
              </button>
            ))}
          </div>
        </div>

        <DropZone
          id="zone-left"
          side="left"
          items={config.left}
          onSwap={swapSide}
          onRemove={remove}
          onMove={moveInSide}
        />
        <DropZone
          id="zone-right"
          side="right"
          items={config.right}
          onSwap={swapSide}
          onRemove={remove}
          onMove={moveInSide}
        />

        {pool.length > 0 && (
          <div className="widget-config-pool">
            <div className="widget-config-pool-chips">
              {pool.map((id) => (
                <PoolChip
                  key={id}
                  id={id}
                  canAddLeft={config.left.length < MAX_PER_ZONE}
                  canAddRight={config.right.length < MAX_PER_ZONE}
                  onAdd={addToSide}
                />
              ))}
            </div>
          </div>
        )}

        <div className="widget-metrics-opts">
          <div className="widget-metrics-row">
            <span className="widget-metrics-label">
              {t("widgets.metrics.interval")}
            </span>
            <div className="widget-metrics-seg">
              {METRIC_INTERVALS.map((opt) => (
                <button
                  key={opt.value}
                  type="button"
                  className={`widget-preset-btn${metricInterval === opt.value ? " active" : ""}`}
                  onClick={() => {
                    setMetricInterval(opt.value);
                    persistMetricSetting(
                      "nectar-metrics-interval",
                      String(opt.value),
                    );
                  }}
                >
                  {t(opt.key)}
                </button>
              ))}
            </div>
          </div>

          <div className="widget-metrics-row">
            <span className="widget-metrics-label">
              {t("widgets.metrics.threshold")}
            </span>
            <div className="widget-metrics-seg">
              {METRIC_THRESHOLDS.map((thr) => (
                <button
                  key={thr}
                  type="button"
                  className={`widget-preset-btn${metricThreshold === thr ? " active" : ""}`}
                  onClick={() => {
                    setMetricThreshold(thr);
                    persistMetricSetting(
                      "nectar-metrics-warn-threshold",
                      String(thr),
                    );
                  }}
                >
                  {thr}%
                </button>
              ))}
            </div>
          </div>

          <div className="widget-metrics-row">
            <span className="widget-metrics-label">
              {t("widgets.metrics.bars")}
            </span>
            <button
              type="button"
              role="switch"
              aria-checked={metricBars}
              className={`widget-preset-btn${metricBars ? " active" : ""}`}
              onClick={() => {
                const next = !metricBars;
                setMetricBars(next);
                persistMetricSetting("nectar-metrics-bars", String(next));
              }}
            >
              {metricBars ? t("widgets.metrics.on") : t("widgets.metrics.off")}
            </button>
          </div>
        </div>
      </div>

      <DragOverlay>
        {activeDef ? (
          <div className="widget-pill widget-pill--dragging">
            <activeDef.icon
              size={12}
              strokeWidth={2}
              style={{ color: activeDef.color }}
            />
            <span>{t(`widgets.${activeDef.id}`)}</span>
          </div>
        ) : null}
      </DragOverlay>
    </DndContext>
  );
}
