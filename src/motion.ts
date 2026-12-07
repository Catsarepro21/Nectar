import type { Transition } from "framer-motion";

/**
 * Centralized spring and transition tokens for Nectar's notch, dock, and overlays.
 * Velocity-preserving physics springs calibrated for 60–144Hz displays without
 * expensive offscreen blur repaints or continuous idle loops.
 *
 * Reduced motion is enforced globally via <MotionConfig reducedMotion="user">
 * at every window entrypoint.
 */

/** Notch shell width, height, and corner radius morphing (critically damped). */
export const SHELL_SPRING = {
  type: "spring",
  stiffness: 420,
  damping: 38,
  mass: 0.9,
} as const satisfies Transition;

/** Notch vertical show/hide slide from the top screen edge. */
export const SHELL_Y_SPRING = {
  type: "spring",
  stiffness: 540,
  damping: 42,
  mass: 0.78,
  restDelta: 0.001,
} as const satisfies Transition;

/** Fluid panel reveal for Command Center, Shelf, Calendar, Agent, and Tour views. */
export const PANEL_SPRING = {
  type: "spring",
  stiffness: 460,
  damping: 34,
  mass: 0.85,
} as const satisfies Transition;

/** Crisp panel exit so outgoing content clears cleanly before incoming content settles. */
export const PANEL_EXIT = {
  duration: 0.12,
  ease: [0.4, 0, 1, 1],
} as const satisfies Transition;

/** Tactile hover/tap spring for media transport and quick-action buttons. */
export const CONTROL_SPRING = {
  type: "spring",
  stiffness: 520,
  damping: 30,
  mass: 0.75,
} as const satisfies Transition;

/** Dock container expansion, width/height, and corner radius morphing. */
export const DOCK_SPRING = {
  type: "spring",
  stiffness: 280,
  damping: 30,
  mass: 0.8,
} as const satisfies Transition;

/** Dock icon hover lift, drag, and tap response (damped to prevent vertical wobble). */
export const DOCK_ICON_SPRING = {
  type: "spring",
  stiffness: 520,
  damping: 36,
} as const satisfies Transition;

/** Fast compositor-only fade for icon swaps and transient indicators. */
export const FADE_FAST = {
  duration: 0.14,
  ease: [0.22, 1, 0.36, 1],
} as const satisfies Transition;
