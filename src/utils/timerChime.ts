// Timer chime, synthesized with Web Audio so there's no asset. The context is created on the
// Start/Resume click so autoplay lets it play when the timer ends, suspended on pause/reset,
// and closed 2 seconds after the chime starts so Web Audio threads are released while idle.
const CHIME_CLOSE_DELAY_MS = 2000;

let timerChimeCtx: AudioContext | null = null;
let timerChimeCloseTimer: ReturnType<typeof setTimeout> | null = null;

function cancelPendingChimeClose(): void {
  if (timerChimeCloseTimer !== null) {
    clearTimeout(timerChimeCloseTimer);
    timerChimeCloseTimer = null;
  }
}

export function getTimerChimeCtx(): AudioContext | null {
  try {
    cancelPendingChimeClose();
    if (!timerChimeCtx || timerChimeCtx.state === "closed") {
      timerChimeCtx = new AudioContext();
    }
    if (timerChimeCtx.state === "suspended") {
      timerChimeCtx.resume().catch(() => {});
    }
    return timerChimeCtx;
  } catch {
    return null;
  }
}

export function suspendTimerChimeCtx(): void {
  if (timerChimeCloseTimer !== null) return;
  if (timerChimeCtx && timerChimeCtx.state === "running") {
    timerChimeCtx.suspend().catch(() => {});
  }
}

export function closeTimerChimeCtx(): void {
  cancelPendingChimeClose();
  const ctx = timerChimeCtx;
  timerChimeCtx = null;
  if (ctx && ctx.state !== "closed") {
    ctx.close().catch(() => {});
  }
}

export function playTimerChime(): void {
  cancelPendingChimeClose();
  const ctx = getTimerChimeCtx();
  if (!ctx) return;

  const start = ctx.currentTime + 0.02;
  const master = ctx.createGain();
  master.gain.value = 0.45;
  master.connect(ctx.destination);

  // Rising bell (A5, C#6, E6) with a quiet harmonic.
  const notes = [
    { freq: 880.0, at: 0 },
    { freq: 1108.73, at: 0.18 },
    { freq: 1318.51, at: 0.36 },
  ];
  notes.forEach(({ freq, at }) => {
    const osc = ctx.createOscillator();
    const harmonic = ctx.createOscillator();
    const gain = ctx.createGain();
    const harmonicGain = ctx.createGain();
    osc.type = "sine";
    osc.frequency.value = freq;
    harmonic.type = "sine";
    harmonic.frequency.value = freq * 2.01;
    harmonicGain.gain.value = 0.12;
    gain.gain.setValueAtTime(0.0001, start + at);
    gain.gain.exponentialRampToValueAtTime(0.32, start + at + 0.02);
    gain.gain.exponentialRampToValueAtTime(0.0001, start + at + 1.4);
    osc.connect(gain);
    harmonic.connect(harmonicGain);
    harmonicGain.connect(gain);
    gain.connect(master);
    osc.start(start + at);
    harmonic.start(start + at);
    osc.stop(start + at + 1.5);
    harmonic.stop(start + at + 1.5);
  });

  timerChimeCloseTimer = setTimeout(() => {
    timerChimeCloseTimer = null;
    if (timerChimeCtx === ctx) {
      timerChimeCtx = null;
    }
    if (ctx.state !== "closed") {
      ctx.close().catch(() => {});
    }
  }, CHIME_CLOSE_DELAY_MS);
}

export function getActiveTimerChimeCtx(): AudioContext | null {
  return timerChimeCtx;
}
