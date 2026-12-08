// Custom functions for effects the timeline cannot express. Each must be a pure function of t.
// Register them by name and reference them from timeline.json "custom": [{ "beat": "<beat id>", "fn": "<name>" }].
// The element is the one whose id equals the beat id (or the entry's "el").
//
// window.pv.custom('example', (t, el, ctx) => { el.style.letterSpacing = `${t * 4}px`; });
//
// To drive a GSAP / Lottie / Web Animations animation from the timeline, load the library in scene.html and wrap it:
// window.pv.custom('logo', window.pv.gsap((el, ctx) => { const tl = gsap.timeline(); tl.from(el, { scale: 0, duration: 0.6 }); return tl; }));
// The adapter only seeks the animation (never plays it), so the render stays frame-exact. See timeline.md.
//
// For a shader blend between two screens (wipe, dissolve, circle, push) instead of a plain crossfade, use
// window.pv.transition — the WebGL cousin of the crossfade move. See recipe 17 in recipes.md.
//
// The starter film needs none: its motion is all `moves` in timeline.json — reveals for the phone and the end card,
// a tap on the button, and a crossfade from #shot-home to #shot-detail (the screen the tap opens).
