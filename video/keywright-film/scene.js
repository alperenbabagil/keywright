// The Mac monster's body and legs during the "rampage" beat (starts at 9.7 s; t is seconds into the beat).
// #bot (timeline tracks) carries the jump, run and leap across the room; this function shakes and lifts the
// body and bends the legs: each ankle gets a target and a two-bone IK finds hip and knee angles, so planted
// feet stay put on the floor while the body runs over them.
const L1 = 260, L2 = 230;            // thigh, shin (px)
const SPEED = 700;                   // #bot x speed while running (px/s): 1400 → 2100 over 12.85–13.85 s
const T = 0.5;                       // stride period (s)
const RUN0 = 3.15, RUN1 = 4.15;      // run window, beat time
const DEG = 180 / Math.PI;
const ss = (a, b, x) => { const u = Math.min(1, Math.max(0, (x - a) / (b - a))); return u * u * (3 - 2 * u); };
const mix = (a, b, k) => a + (b - a) * k;

// The body sits 505 px up on nearly straight legs (hips at bot-body y 840, sole 35 px below the ankle, floor at 850).
// key poses: [t, body y, body rotate, left ankle x, y, right ankle x, y] (ankles in hip space, y down)
const KEYS = [
  [1.7, -505, 0, 0, 480, 0, 480],
  [2.0, -345, 4, 38, 320, -22, 320],     // crouch
  [2.13, -515, 7, -64, 475, -110, 460],  // push off
  [2.45, -505, 4, 190, 260, 64, 300],    // tuck in the air
  [2.85, -500, 0, 80, 470, -30, 472],    // reach for the floor
  [3.02, -345, 4, 80, 320, -30, 320],    // land: squash
  [3.15, -440, 6, 64, 415, -48, 415],
];
function keyed(t) {
  if (t <= KEYS[0][0]) return KEYS[0].slice(1);
  for (let i = 1; i < KEYS.length; i++) {
    if (t <= KEYS[i][0]) {
      const a = KEYS[i - 1], b = KEYS[i], k = ss(a[0], b[0], t);
      return a.slice(1).map((v, j) => mix(v, b[j + 1], k));
    }
  }
  return KEYS[KEYS.length - 1].slice(1);
}
function stride(phase, by) {      // one ankle through a stride; phase 0..1, by = body y
  const S = SPEED * T / 2, ground = -25 - by;   // ankle height when the sole is on the floor
  if (phase < 0.5) return [mix(S / 2, -S / 2, phase / 0.5), ground];              // planted, sliding back under the hip
  const q = (phase - 0.5) / 0.5;
  return [mix(-S / 2, S / 2, ss(0, 1, q)) - 50 * Math.sin(Math.PI * q), ground - 170 * Math.sin(Math.PI * q)];
}
function running(t) {
  const u = t - RUN0, p = (u / T) % 1;
  const by = -470 - 25 * Math.abs(Math.cos(2 * Math.PI * u / T));
  return [by, 7, ...stride(p, by), ...stride((p + 0.5) % 1, by)];
}
function pose(t) {
  if (t < RUN0) return keyed(t);
  const run = running(t);
  if (t < RUN0 + 0.12) return keyed(RUN0).map((v, j) => mix(v, run[j], ss(RUN0, RUN0 + 0.12, t)));
  if (t <= RUN1) return run;
  const leap = [-525, 9, 370, 270, -340, 265];          // hurdle split through the window
  return running(RUN1).map((v, j) => mix(v, leap[j], ss(RUN1, RUN1 + 0.2, t)));
}
function ik(ax, ay) {             // returns [thigh, shin, shoe] world angles (rad, + = towards +x)
  const d = Math.min(L1 + L2 - 0.5, Math.max(30, Math.hypot(ax, ay)));
  const a = Math.atan2(ax, ay);
  const b = Math.acos(Math.min(1, (L1 * L1 + d * d - L2 * L2) / (2 * L1 * d)));
  const t1 = a + b;                                    // knee points forward
  const kx = L1 * Math.sin(t1), ky = L1 * Math.cos(t1);
  const t2 = Math.atan2(ax - kx, ay - ky);
  return [t1, t2];
}
window.pv.custom('monster', (t) => {
  const body = document.getElementById('bot-body');
  // shake 0.3–1.3 s, then grow legs 1.3–1.7 s
  const shake = t > 0.3 && t < 1.3 ? 1 : 0;
  const sx = shake * 10 * Math.sin(2 * Math.PI * 17 * t), sr = shake * 2.6 * Math.sin(2 * Math.PI * 17 * t + 1.3);
  let g = 0;
  if (t >= 1.3) { const u = Math.min(1, (t - 1.3) / 0.4); g = 1 - Math.pow(1 - u, 3) * (1 + 1.6 * u); }   // grows with a small overshoot
  let [by, rot, lx, ly, rx, ry] = t < 1.7 ? [-505 * g, 0, 0, 480, 0, 480] : pose(t);
  body.style.transform = `translate(${sx}px, ${by}px) rotate(${sr + rot}deg)`;
  document.getElementById('foot').style.opacity = String(1 - g);
  for (const [side, ax, ay] of [['l', lx, ly], ['r', rx, ry]]) {
    const [t1, t2] = ik(ax, ay);
    document.getElementById(`leg-${side}-w`).style.transform = `scaleY(${g})`;
    document.getElementById(`leg-${side}`).style.transform = `rotate(${-t1 * DEG - rot}deg)`;
    document.getElementById(`shin-${side}`).style.transform = `rotate(${-(t2 - t1) * DEG}deg)`;
    document.getElementById(`shoe-${side}`).style.transform = `rotate(${t2 * DEG}deg)`;
  }
});
