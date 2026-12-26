// PLAN-phase2.md 4's WebGL map. Plain WebGL2, no MapLibre/deck.gl basemap (decision 0069). Homes stand
// on real parcels or an invented grid (decision 0086). Real ones get real terrain and plot borders under
// them (decision 0094), and there is no street map. Points
// come from Dashboard's own SignalR hub (decision 0069's server-side downsampling), at the hub's own
// fixed broadcast rate - this file never polls anything itself.

let connection = null;
let gl = null;
let program = null;
let positionBuffer = null;
let colorBuffer = null;
let pointCount = 0;
let dataPointCount = 0;
let measuredPointCount = 0;
let latestSnapshot = null;
let lastLiveSnapshot = null;
let replayFrame = null;
let colorMode = "load";
let modeSelect = null;
let status = null;
let receiver = null;
let circuitSelect = null;
let zoomIn = null;
let zoomOut = null;
let reset = null;
let cloudToggle = null;
let canvas = null;
let selectedCircuit = null;
let selectedHome = null;
let circuits = new Map();
let homePositions = new Map();
let circuitIds = "";
let centerX = 0.5;
let centerY = 0.5;
let zoom = 1;
let pointer = null;

// The view actually on screen. It eases toward centerX/centerY/zoom after a selection, while hit
// testing and labels use the destination directly.
let view = { x: 0.5, y: 0.5, zoom: 1 };
let tween = null;
let frame = 0;
let lastDraw = 0;
let rippleProgram = null;
let flowBuffer = null;
let visibleCount = 0;
let highlighted = -1;
let rippleCount = 0;
let spacingBuffer = null;
let measured = null;
let homeZoom = 1;
let localStart = null; // the local time at sim second zero, as if it were UTC

// The sunlight field moving over the ground: two textures, faded from the older to the newer.
let groundProgram = null;
let smoothSkyProgram = null;
let skyTextures = null;
let rawSkyTexture = null;
let skyFramebuffer = null;
let skyLight = [0, 0];
let skyShown = false;
let skyFade = null;
let cloudy = false; // the sky on the map has clouds in it
let cloudsWanted = true;

// Real terrain and plot borders, only under homes that stand on real plots.
let terrainTexture = null;
let terrainState = "none"; // then "loading", and "ready" or "failed"
let terrainProgram = null;
let terrainView = null; // the terrain as last drawn
let terrainViewKey = "";
let terrainDraws = 0;
let terrainFramebuffer = null;
let plotProgram = null;
let plotLines = null;
let plotState = "none";

// Plots are too small to outline until the map is this far in, and fully drawn by the second.
const PLOTS_FROM_ZOOM = 3;
const PLOTS_FULL_ZOOM = 8;
const PLOT_TILES = 32;
// Plot lines are at most 300 m long and filed by their middle, on a map 20 km wide.
const PLOT_TILE_MARGIN = 150 / 20000;
const SKY_FADE_MS = 900;
// Sunlight, 0-255, above which a patch of sky is too thin a cloud to see.
const CLEAR_SKY = 250;
const MAX_ZOOM = 400;
const TWEEN_MS = 500;
const IDLE_KW = 0.05;
// Beyond this, homes are too small on screen for a ripple around each to be readable.
const MAX_PULSING_CITY = 20000;
// Homes farther apart than this share of the map are treated as this far apart.
const CITY_SPACING = 0.05;
// Rings stop just short of halfway to the nearest home, so they never reach its rings or its square.
const RING_SHARE = 0.95;
const HOME_SHARE = 0.4;
const MIN_RING_PX = 14;
const MAX_RING_PX = 48;
const reducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)");

// Without a graphics card (some virtual machines and remote desktops) the processor draws every
// frame, and constant motion starves the rest of the page. Show the same picture, still.
let softwareRendering = false;
function motionOff() { return reducedMotion.matches || softwareRendering; }

// Ripples mean power is moving now. They hold still while the city is paused or not reporting.
let still = false;
function ripplesOff() { return motionOff() || still; }

export function setStill(value) {
  still = value;
  if (canvas) canvas.dataset.still = value;
  draw(performance.now());
}

// The map's half of the site's themes (decision 0092); app.css has the page's. Each ground and cloud is a
// pair, night then noon. Everything the map draws, and its key, takes its color from here.
const THEMES = {
  night: {
    clear: "#0b0f12", ground: ["#090d13", "#122624"], cloud: ["#171a24", "#2b333d"], relief: 0.35,
    water: ["#0b1822", "#1b3a4a"], contour: "#a08a68", hills: 0.25, plot: "#7fa39c",
    using: "#3399e6", usingMore: "#cc99e6", sending: "#339966", sendingMore: "#33e666", unknown: "#99999e",
    called: "#f2a633", eligible: "#40bfa6", overloaded: "#e64040", withinLimits: "#40a6d9", selected: "#ffbf59",
    ringOut: "#40e673", ringIn: "#59b3ff", pulse: "#1af2ff",
  },
  day: {
    clear: "#d9dec3", ground: ["#ccd1c3", "#d9dec3"], cloud: ["#dfddd1", "#f4efe0"], relief: 0.1,
    water: ["#a3b7bb", "#a9c6cc"], contour: "#94713f", hills: 0.06, plot: "#6f7358",
    using: "#1f78b8", usingMore: "#7a4fa8", sending: "#4d7f00", sendingMore: "#366000", unknown: "#737876",
    called: "#b05e00", eligible: "#1a7a6e", overloaded: "#c62f2b", withinLimits: "#1f78b8", selected: "#cb4b16",
    ringOut: "#4d7f00", ringIn: "#1f78b8", pulse: "#00b4d8",
  },
};
const rgb = hex => [1, 3, 5].map(at => parseInt(hex.slice(at, at + 2), 16) / 255);
const blend = (from, to, share) => rgb(from).map((value, i) => value + (rgb(to)[i] - value) * share);
const activeTheme = () => THEMES[document.documentElement.dataset.theme] ?? THEMES.night;
let theme = activeTheme();

function changeTheme() {
  theme = activeTheme();
  updateLegend();
  if (latestSnapshot) redraw();
  else draw(performance.now());
}

function setColor(target, name, color) {
  gl.uniform3fv(gl.getUniformLocation(target, name), color);
}

const VIEW_TRANSFORM = `
  uniform vec2 u_center;
  uniform float u_zoom;
  uniform float u_pointSize;
  vec4 toClip(vec2 position) {
    // position is in [0, 1] x [0, 1]; clip space is [-1, 1] with Y flipped.
    vec2 clip = (position - u_center) * u_zoom * 2.0;
    return vec4(clip.x, -clip.y, 0.0, 1.0);
  }
`;

const VERTEX_SHADER = `#version 300 es
  layout(location = 0) in vec2 a_position;
  layout(location = 1) in vec3 a_color;
  ${VIEW_TRANSFORM}
  out vec3 v_color;
  void main() {
    gl_Position = toClip(a_position);
    gl_PointSize = u_pointSize;
    v_color = a_color;
  }
`;

const FRAGMENT_SHADER = `#version 300 es
  precision mediump float;
  in vec3 v_color;
  out vec4 outColor;
  void main() {
    outColor = vec4(v_color, 1.0);
  }
`;

// Plot borders, in whole meters from the north-west corner of a 20 km map.
const PLOT_VERTEX_SHADER = `#version 300 es
  layout(location = 0) in vec2 a_meters;
  ${VIEW_TRANSFORM}
  void main() {
    gl_Position = toClip(a_meters / 20000.0);
  }
`;

const PLOT_FRAGMENT_SHADER = `#version 300 es
  precision mediump float;
  uniform vec3 u_line;
  uniform float u_strength;
  out vec4 outColor;
  void main() {
    outColor = vec4(u_line, u_strength);
  }
`;

// The whole map as one rectangle: green ground with clouds over it, both dimming towards night.
const GROUND_VERTEX_SHADER = `#version 300 es
  ${VIEW_TRANSFORM}
  out vec2 v_place;
  void main() {
    v_place = vec2(gl_VertexID & 1, gl_VertexID >> 1);
    gl_Position = toClip(v_place);
  }
`;

// Smoothing a sky is slow to draw, so each new one is smoothed once into a texture of this size.
const SMOOTH_SKY_PX = 512;

const SMOOTH_SKY_VERTEX_SHADER = `#version 300 es
  out vec2 v_place;
  void main() {
    v_place = vec2(gl_VertexID & 1, gl_VertexID >> 1);
    gl_Position = vec4(v_place * 2.0 - 1.0, 0.0, 1.0);
  }
`;

// Red is how much cloud there is. Green is its relief, with 0.5 as flat.
const SMOOTH_SKY_FRAGMENT_SHADER = `#version 300 es
  precision highp float;
  uniform sampler2D u_sky;
  in vec2 v_place;
  out vec4 outColor;

  // Smooth (cubic) sampling. Plain sampling shows the sky's cells as diamonds when zoomed in.
  float cloudAt(vec2 place) {
    vec2 size = vec2(textureSize(u_sky, 0));
    vec2 at = place * size - 0.5;
    vec2 f = fract(at);
    vec2 cell = floor(at);
    vec2 w0 = (1.0 - f) * (1.0 - f) * (1.0 - f) / 6.0;
    vec2 w1 = (4.0 - 6.0 * f * f + 3.0 * f * f * f) / 6.0;
    vec2 w3 = f * f * f / 6.0;
    vec2 near = w0 + w1;
    vec2 far = 1.0 - near;
    vec2 a = (cell - 0.5 + w1 / near) / size;
    vec2 b = (cell + 1.5 + w3 / far) / size;
    return 1.0 - mix(mix(texture(u_sky, b).r, texture(u_sky, vec2(a.x, b.y)).r, near.x),
                     mix(texture(u_sky, vec2(b.x, a.y)).r, texture(u_sky, a).r, near.x), near.y);
  }

  void main() {
    float cloud = cloudAt(v_place);
    // Lit from the north-west, so a cloud's near edge is bright and its far edge is shaded.
    outColor = vec4(cloud, 0.5 + 0.5 * (cloud - cloudAt(v_place - 0.006)), 0.0, 1.0);
  }
`;

// Drawing height lines is slow without a graphics card, so each view of them is drawn once into a texture.
// Red is how lit the slope is, with 0.5 as flat. Green is how strong a height line is. Blue is water.
const TERRAIN_FRAGMENT_SHADER = `#version 300 es
  precision highp float;
  uniform highp sampler2D u_terrain; // red and blue are the height, coarse and fine; green is water
  uniform float u_zoom;
  in vec2 v_place;
  out vec4 outColor;

  // Meters above the lowest height stored (data/terrain.py), in eighths.
  float storedHeight(ivec2 at) {
    vec2 parts = texelFetch(u_terrain, clamp(at, ivec2(0), textureSize(u_terrain, 0) - 1), 0).rb;
    return (parts.r * 65280.0 + parts.g * 255.0) / 8.0;
  }

  vec4 cubic(float f) {
    float g = 1.0 - f;
    return vec4(g * g * g, 4.0 - 6.0 * f * f + 3.0 * f * f * f, 4.0 - 6.0 * g * g + 3.0 * g * g * g, f * f * f) / 6.0;
  }

  // Smooth (cubic) sampling, so lines curve between the stored points at any zoom.
  float heightAt(vec2 place) {
    vec2 at = place * vec2(textureSize(u_terrain, 0)) - 0.5;
    ivec2 cell = ivec2(floor(at));
    vec4 across = cubic(fract(at.x));
    vec4 down = cubic(fract(at.y));
    float height = 0.0;
    for (int y = 0; y < 4; y++) {
      for (int x = 0; x < 4; x++) height += across[x] * down[y] * storedHeight(cell + ivec2(x - 1, y - 1));
    }
    return height;
  }

  // A line this many pixels wide at every multiple of step, fading out where slopes would pack them solid.
  float contour(float height, float perPixel, float step, float width) {
    float away = abs(fract(height / step + 0.5) - 0.5) * step / perPixel;
    return clamp(width * 0.5 + 0.5 - away, 0.0, 1.0) * smoothstep(2.0, 6.0, step / perPixel);
  }

  void main() {
    float height = heightAt(v_place);
    vec2 slope = vec2(dFdx(height), dFdy(height));
    float perPixel = max(length(slope), 0.0001);
    // Lit from the north-west. The map is 20 km wide.
    slope /= vec2(dFdx(v_place.x), dFdy(v_place.y)) * 20000.0;
    // Every 20 m, then every 10 m and 5 m as the map comes closer. Each 100 m is heavier. Heights are stored
    // from 400 m, a multiple of them all.
    float line = 0.4 * max(contour(height, perPixel, 20.0, 1.0),
      max(contour(height, perPixel, 10.0, 1.0) * smoothstep(2.0, 4.0, u_zoom),
          contour(height, perPixel, 5.0, 1.0) * smoothstep(8.0, 14.0, u_zoom)));
    line = max(line, 0.55 * contour(height, perPixel, 100.0, 1.5));
    outColor = vec4(0.5 + 0.5 * tanh(2.0 * (slope.x + slope.y)), line, texture(u_terrain, v_place).g, 1.0);
  }
`;

const GROUND_FRAGMENT_SHADER = `#version 300 es
  precision highp float;
  uniform sampler2D u_before;
  uniform sampler2D u_after;
  uniform vec2 u_light;
  uniform float u_fade;
  uniform vec3 u_groundNight;
  uniform vec3 u_groundNoon;
  uniform vec3 u_cloudNight;
  uniform vec3 u_cloudNoon;
  uniform float u_relief;
  uniform sampler2D u_terrain; // this view of the terrain, pixel for pixel
  uniform float u_hills;
  uniform vec3 u_contour;
  uniform vec3 u_waterNight;
  uniform vec3 u_waterNoon;
  uniform float u_cloudiness;
  in vec2 v_place;
  out vec4 outColor;

  void main() {
    float light = mix(u_light.x, u_light.y, u_fade);
    vec2 sky = mix(texture(u_before, v_place).rg, texture(u_after, v_place).rg, u_fade);
    float cloud = sky.r;
    float relief = sky.g * 2.0 - 1.0;
    vec3 ground = mix(u_groundNight, u_groundNoon, light);
    if (u_hills > 0.0) {
      vec3 terrain = texelFetch(u_terrain, ivec2(gl_FragCoord.xy), 0).rgb;
      ground *= 1.0 + u_hills * (terrain.r * 2.0 - 1.0);
      ground = mix(ground, u_contour, terrain.g * mix(0.6, 1.0, light));
      ground = mix(ground, mix(u_waterNight, u_waterNoon, light), terrain.b);
    }
    vec3 top = mix(u_cloudNight, u_cloudNoon, light) * (1.0 + u_relief * relief);
    outColor = vec4(mix(ground, top, cloud * u_cloudiness), 1.0);
  }
`;

// a_flow.x is signed strength in [-1, 1] (positive draws, decision 0001); a_flow.y staggers homes.
const RIPPLE_VERTEX_SHADER = `#version 300 es
  layout(location = 0) in vec2 a_position;
  layout(location = 2) in vec2 a_flow;
  layout(location = 3) in float a_spacing;
  uniform float u_spread;
  uniform bool u_vpp;
  ${VIEW_TRANSFORM}
  out vec2 v_flow;
  out float v_size;
  void main() {
    // Every ring is the same size. Where one would touch a neighbor's, zooming in reveals it.
    v_size = u_pointSize;
    gl_Position = a_flow.x == 0.0 || (!u_vpp && a_spacing * u_spread < v_size) ? vec4(2.0, 2.0, 2.0, 1.0) : toClip(a_position);
    gl_PointSize = v_size;
    v_flow = a_flow;
  }
`;

// Rings leave a home that is sending power out and close in on one that is drawing it.
const RIPPLE_FRAGMENT_SHADER = `#version 300 es
  precision highp float;
  uniform float u_time;
  uniform vec3 u_ringOut;
  uniform vec3 u_ringIn;
  uniform vec3 u_pulse;
  uniform bool u_vpp;
  in vec2 v_flow;
  in float v_size;
  out vec4 outColor;
  void main() {
    if (u_vpp) {
      // City homes sit too close for rings, so one the VPP has called pulses inside its own square.
      float pulse = 0.5 + 0.5 * cos(6.2832 * (u_time * 0.4 + v_flow.y));
      outColor = vec4(u_pulse, 0.35 + 0.65 * pulse);
      return;
    }

    // Square rings, matching the square homes they come from.
    vec2 offset = abs(gl_PointCoord - 0.5) * 2.0;
    float d = max(offset.x, offset.y);
    bool sending = v_flow.x < 0.0;
    float alpha = 0.0;
    for (int i = 0; i < 2; i++) {
      float age = fract(u_time * 0.4 + v_flow.y + float(i) * 0.5);
      float radius = sending ? age : 1.0 - age;
      // Fade at the rim, and at the center so a ring never pops in or out.
      float fade = (1.0 - radius) * smoothstep(0.0, 0.2, radius);
      alpha += (1.0 - smoothstep(0.0, 4.0 / v_size, abs(d - radius))) * fade;
    }
    vec3 color = sending ? u_ringOut : u_ringIn;
    outColor = vec4(color, clamp(alpha * (0.6 + 1.1 * abs(v_flow.x)), 0.0, 1.0));
  }
`;

function compileShader(glContext, type, source) {
  const shader = glContext.createShader(type);
  glContext.shaderSource(shader, source);
  glContext.compileShader(shader);
  if (!glContext.getShaderParameter(shader, glContext.COMPILE_STATUS)) {
    const info = glContext.getShaderInfoLog(shader);
    glContext.deleteShader(shader);
    throw new Error(`Shader compile failed: ${info}`);
  }

  return shader;
}

function linkProgram(vertexSource, fragmentSource) {
  const linked = gl.createProgram();
  gl.attachShader(linked, compileShader(gl, gl.VERTEX_SHADER, vertexSource));
  gl.attachShader(linked, compileShader(gl, gl.FRAGMENT_SHADER, fragmentSource));
  gl.linkProgram(linked);
  if (!gl.getProgramParameter(linked, gl.LINK_STATUS)) {
    throw new Error(`Program link failed: ${gl.getProgramInfoLog(linked)}`);
  }

  return linked;
}

// A sector shows what each home is doing now. The city overview keeps the metered interval.
function loadOf(point) {
  return selectedCircuit == null ? point.netLoadKw : point.liveKw ?? point.netLoadKw;
}

function initGl(canvasId) {
  canvas = document.getElementById(canvasId);
  gl = canvas.getContext("webgl2");
  if (!gl) {
    console.error("fleet-map: WebGL2 is not available in this browser.");
    return;
  }

  const info = gl.getExtension("WEBGL_debug_renderer_info");
  const renderer = info ? gl.getParameter(info.UNMASKED_RENDERER_WEBGL) : "";
  softwareRendering = /swiftshader|llvmpipe|software|basic render/i.test(renderer);
  document.documentElement.classList.toggle("software-rendering", softwareRendering);

  program = linkProgram(VERTEX_SHADER, FRAGMENT_SHADER);
  rippleProgram = linkProgram(RIPPLE_VERTEX_SHADER, RIPPLE_FRAGMENT_SHADER);
  groundProgram = linkProgram(GROUND_VERTEX_SHADER, GROUND_FRAGMENT_SHADER);
  plotProgram = linkProgram(PLOT_VERTEX_SHADER, PLOT_FRAGMENT_SHADER);
  terrainProgram = linkProgram(GROUND_VERTEX_SHADER, TERRAIN_FRAGMENT_SHADER);
  terrainFramebuffer = gl.createFramebuffer();
  terrainView = gl.createTexture();
  terrainViewKey = "";
  terrainTexture = plotLines = null;
  terrainState = plotState = "none";
  smoothSkyProgram = linkProgram(SMOOTH_SKY_VERTEX_SHADER, SMOOTH_SKY_FRAGMENT_SHADER);
  rawSkyTexture = gl.createTexture();
  skyFramebuffer = gl.createFramebuffer();
  skyTextures = [gl.createTexture(), gl.createTexture()];
  for (const texture of skyTextures) {
    fillTexture(texture, gl.RG8, SMOOTH_SKY_PX, gl.RG, null);
  }

  positionBuffer = gl.createBuffer();
  colorBuffer = gl.createBuffer();
  flowBuffer = gl.createBuffer();
  spacingBuffer = gl.createBuffer();
  gl.blendFuncSeparate(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
}

// Positive draws from the grid, negative exports (decision 0001).
function colorFor(point) {
  if (colorMode === "stress") {
    return rgb(point.circuitConstrained ? theme.overloaded : theme.withinLimits);
  }

  if (colorMode === "dispatch") {
    if (point.underDispatch) {
      return rgb(theme.called);
    }

    return rgb(point.eligible ? theme.eligible : theme.unknown);
  }

  const kw = loadOf(point);
  if (kw == null) {
    return rgb(theme.unknown);
  }

  const load = Math.max(-10, Math.min(10, kw)) / 10; // normalize to [-1, 1]
  if (load >= 0) {
    return blend(theme.using, theme.usingMore, load);
  }

  return blend(theme.sending, theme.sendingMore, -load);
}

function render(snapshot, refresh = true) {
  if (!gl || !program) {
    return;
  }

  const points = snapshot.points || [];
  latestSnapshot = snapshot;
  if (refresh) {
    pointCount = points.length;
    dataPointCount = 0;
    measuredPointCount = 0;
    indexPoints(points);
    for (const point of points) {
      if (point.netLoadKw != null) {
        dataPointCount++;
        if (point.measured) {
          measuredPointCount++;
        }
      }
    }
  }
  if (snapshot.realGround) loadTerrain();
  upload(points);
  draw(performance.now());
  if (status) {
    status.dataset.simTime = snapshot.simTimeSeconds;
    status.textContent = `${replayFrame === null ? "" : "Replay · "}Homes: ${pointCount.toLocaleString()} · Metered: ${measuredPointCount.toLocaleString()} · Estimated: ${(dataPointCount - measuredPointCount).toLocaleString()} · ${timeLabel(snapshot.simTimeSeconds)}`;
  }
  updateSelectionLabel();
}

// The city's own clock when the run has one, as everywhere else on the page.
function timeLabel(simSeconds) {
  if (localStart === null) return `t=${simSeconds}s`;
  return new Date(localStart + (simSeconds * 1000)).toLocaleTimeString("en-US", { hour: "numeric", minute: "2-digit", timeZone: "UTC" });
}

export function setLocalStart(milliseconds) {
  localStart = milliseconds;
  redraw();
}

// field is a base64 square of sunlight, 0-255, over the whole map. light is how strong the sun is.
export function setSky(field, columns, light) {
  if (!gl || !groundProgram) return;
  if (!field) {
    skyShown = cloudy = false;
    updateCloudToggle();
    draw(performance.now());
    return;
  }

  const first = !skyShown;
  const bytes = Uint8Array.from(atob(field), character => character.charCodeAt(0));
  if (canvas) canvas.dataset.sunlight = (bytes.reduce((sum, value) => sum + value, 0) / bytes.length / 255).toFixed(2);
  cloudy = bytes.some(value => value < CLEAR_SKY);
  updateCloudToggle();
  skyTextures.reverse();
  skyLight = [skyLight[1], light];
  fillTexture(rawSkyTexture, gl.R8, columns, gl.RED, bytes);
  for (const texture of first ? skyTextures : [skyTextures[1]]) smoothSky(texture);

  skyShown = true;
  skyFade = first || motionOff() ? null : performance.now();
  draw(performance.now());
}

// Usable only while there are clouds to show or hide. A replay has none.
function updateCloudToggle() {
  if (!cloudToggle) return;
  cloudToggle.disabled = !cloudy || replayFrame !== null;
  cloudToggle.setAttribute("aria-pressed", cloudsWanted);
}

function toggleClouds() {
  cloudsWanted = !cloudsWanted;
  updateCloudToggle();
  draw(performance.now());
}

function fillTexture(texture, storage, size, format, bytes) {
  gl.bindTexture(gl.TEXTURE_2D, texture);
  gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
  gl.texImage2D(gl.TEXTURE_2D, 0, storage, size, size, 0, format, gl.UNSIGNED_BYTE, bytes);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
}

function showGroundState() {
  if (canvas) {
    canvas.dataset.terrain = terrainState;
    canvas.dataset.plots = plotState;
  }
  const key = document.getElementById("fleet-map-ground");
  if (key) key.hidden = terrainState !== "ready" || !latestSnapshot?.realGround;
}

async function loadTerrain() {
  if (terrainState !== "none") {
    showGroundState();
    return;
  }
  terrainState = "loading";
  const target = gl;
  try {
    const picture = new Image();
    picture.src = "ground/spokane-terrain.png";
    await picture.decode();
    if (gl !== target) return; // the map was opened again meanwhile
    terrainTexture = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, terrainTexture);
    // The picture holds heights, so its values must arrive untouched.
    gl.pixelStorei(gl.UNPACK_COLORSPACE_CONVERSION_WEBGL, gl.NONE);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGB8, gl.RGB, gl.UNSIGNED_BYTE, picture);
    gl.generateMipmap(gl.TEXTURE_2D);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    terrainState = "ready";
  } catch (error) {
    if (gl !== target) return;
    terrainState = "failed";
    console.error("fleet-map: the terrain did not load.", error);
  }
  showGroundState();
  draw(performance.now());
}

// Fetched the first time the map is close enough to show them. The file is the number of lines in each
// tile, west to east and then south, followed by every line as two points (data/terrain.py).
async function loadPlots() {
  plotState = "loading";
  const target = gl;
  try {
    const reply = await fetch("ground/spokane-lots.bin");
    if (!reply.ok) throw new Error(`HTTP ${reply.status}`);
    const bytes = await reply.arrayBuffer();
    if (gl !== target) return;
    const counts = new Uint32Array(bytes, 0, PLOT_TILES * PLOT_TILES);
    const starts = [0];
    for (const count of counts) starts.push(starts[starts.length - 1] + count);
    const shape = gl.createVertexArray();
    gl.bindVertexArray(shape);
    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
    gl.bufferData(gl.ARRAY_BUFFER, new Uint16Array(bytes, counts.byteLength), gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 2, gl.UNSIGNED_SHORT, false, 0, 0);
    gl.bindVertexArray(null);
    plotLines = { shape, starts };
    plotState = "ready";
  } catch (error) {
    if (gl !== target) return;
    plotState = "failed";
    console.error("fleet-map: the plot borders did not load.", error);
  }
  showGroundState();
  draw(performance.now());
}

function drawPlots() {
  if (!latestSnapshot?.realGround || view.zoom <= PLOTS_FROM_ZOOM) return;
  if (plotState === "none") loadPlots();
  if (!plotLines) return;
  useView(plotProgram, 1);
  setColor(plotProgram, "u_line", rgb(theme.plot));
  gl.uniform1f(gl.getUniformLocation(plotProgram, "u_strength"),
    0.55 * Math.min(1, (view.zoom - PLOTS_FROM_ZOOM) / (PLOTS_FULL_ZOOM - PLOTS_FROM_ZOOM)));
  const tile = place => Math.max(0, Math.min(PLOT_TILES - 1, Math.floor(place * PLOT_TILES)));
  const reach = 0.5 / view.zoom + PLOT_TILE_MARGIN;
  gl.enable(gl.BLEND);
  gl.bindVertexArray(plotLines.shape);
  for (let row = tile(view.y - reach); row <= tile(view.y + reach); row++) {
    const first = plotLines.starts[row * PLOT_TILES + tile(view.x - reach)];
    const end = plotLines.starts[row * PLOT_TILES + tile(view.x + reach) + 1];
    gl.drawArrays(gl.LINES, first * 2, (end - first) * 2);
  }
  gl.bindVertexArray(null);
  gl.disable(gl.BLEND);
}

// Draws the raw sky into a texture, smoothed. draw() sets its own viewport afterwards.
function smoothSky(target) {
  gl.bindFramebuffer(gl.FRAMEBUFFER, skyFramebuffer);
  gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, target, 0);
  gl.viewport(0, 0, SMOOTH_SKY_PX, SMOOTH_SKY_PX);
  gl.useProgram(smoothSkyProgram);
  gl.bindTexture(gl.TEXTURE_2D, rawSkyTexture);
  gl.uniform1i(gl.getUniformLocation(smoothSkyProgram, "u_sky"), 0);
  gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
  gl.bindFramebuffer(gl.FRAMEBUFFER, null);
}

// Draws the terrain for this view, unless it is the one already drawn.
function drawTerrain() {
  const size = gl.canvas.width;
  const key = [view.x, view.y, view.zoom, size].join();
  if (key === terrainViewKey) return;
  if (!terrainViewKey.endsWith(`,${size}`)) fillTexture(terrainView, gl.RGBA8, size, gl.RGBA, null);
  terrainViewKey = key;
  terrainDraws++;
  gl.bindFramebuffer(gl.FRAMEBUFFER, terrainFramebuffer);
  gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, terrainView, 0);
  useView(terrainProgram, 1);
  gl.bindTexture(gl.TEXTURE_2D, terrainTexture);
  gl.uniform1i(gl.getUniformLocation(terrainProgram, "u_terrain"), 0);
  gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
  gl.bindFramebuffer(gl.FRAMEBUFFER, null);
}

function drawGround(now) {
  // A replay frame does not record its sky, and today's would be the wrong one.
  const sky = skyShown && replayFrame === null;
  const terrain = terrainTexture !== null && !!latestSnapshot?.realGround;
  if (!sky && !terrain) return;
  if (terrain) drawTerrain();
  const fade = skyFade === null ? 1 : Math.min(1, Math.max(0, (now - skyFade) / SKY_FADE_MS));
  if (fade === 1) skyFade = null;
  useView(groundProgram, 1);
  for (let unit = 0; unit < 2; unit++) {
    gl.activeTexture(gl.TEXTURE0 + unit);
    gl.bindTexture(gl.TEXTURE_2D, skyTextures[unit]);
  }
  gl.activeTexture(gl.TEXTURE0);
  gl.uniform1i(gl.getUniformLocation(groundProgram, "u_before"), 0);
  gl.uniform1i(gl.getUniformLocation(groundProgram, "u_after"), 1);
  gl.uniform1i(gl.getUniformLocation(groundProgram, "u_terrain"), 2);
  gl.activeTexture(gl.TEXTURE2);
  gl.bindTexture(gl.TEXTURE_2D, terrain ? terrainView : null);
  gl.activeTexture(gl.TEXTURE0);
  gl.uniform1f(gl.getUniformLocation(groundProgram, "u_hills"), terrain ? theme.hills : 0);
  setColor(groundProgram, "u_contour", rgb(theme.contour));
  setColor(groundProgram, "u_waterNight", rgb(theme.water[0]));
  setColor(groundProgram, "u_waterNoon", rgb(theme.water[1]));
  // Terrain stays readable through a cloud, and without a sky it is lit as if by an ordinary day.
  gl.uniform1f(gl.getUniformLocation(groundProgram, "u_cloudiness"), !sky || !cloudsWanted ? 0 : terrain ? 0.6 : 0.9);
  gl.uniform2f(gl.getUniformLocation(groundProgram, "u_light"), sky ? skyLight[0] : 0.7, sky ? skyLight[1] : 0.7);
  gl.uniform1f(gl.getUniformLocation(groundProgram, "u_fade"), fade);
  gl.uniform1f(gl.getUniformLocation(groundProgram, "u_relief"), theme.relief);
  setColor(groundProgram, "u_groundNight", rgb(theme.ground[0]));
  setColor(groundProgram, "u_groundNoon", rgb(theme.ground[1]));
  setColor(groundProgram, "u_cloudNight", rgb(theme.cloud[0]));
  setColor(groundProgram, "u_cloudNoon", rgb(theme.cloud[1]));
  gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
}

// Sends the visible homes to the GPU. Panning, zooming and animating only redraw.
function upload(points) {
  const visible = selectedCircuit == null ? points : (circuits.get(selectedCircuit)?.points ?? []);
  const positions = new Float32Array(visible.length * 2);
  const colors = new Float32Array(visible.length * 3);
  const pulses = selectedCircuit == null && visible.length <= MAX_PULSING_CITY;
  const flows = new Float32Array(selectedCircuit == null && !pulses ? 0 : visible.length * 2);
  highlighted = -1;
  rippleCount = 0;
  visibleCount = visible.length;
  for (let i = 0; i < visible.length; i++) {
    const point = visible[i];
    positions[(i * 2) + 0] = point.x;
    positions[(i * 2) + 1] = point.y;
    colors.set(colorFor(point), i * 3);
    if (selectedHome != null && point.homeId === selectedHome) {
      highlighted = i;
      colors.set(rgb(theme.selected), i * 3);
    }
    if (pulses && point.underDispatch) {
      // The city view ripples only where the VPP is at work.
      flows[(i * 2) + 0] = -0.8;
      flows[(i * 2) + 1] = (point.homeId * 0.618034) % 1;
      rippleCount++;
    }
    const kw = selectedCircuit == null ? null : loadOf(point);
    if (kw != null && Math.abs(kw) >= IDLE_KW) {
      flows[(i * 2) + 0] = Math.sign(kw) * Math.min(1, Math.sqrt(Math.abs(kw) / 6));
      flows[(i * 2) + 1] = (point.homeId * 0.618034) % 1;
      rippleCount++;
    }
  }

  const spacing = selectedCircuit == null ? new Float32Array(visible.length).fill(CITY_SPACING) : spacingOf(selectedCircuit, visible);
  gl.bindBuffer(gl.ARRAY_BUFFER, spacingBuffer);
  gl.bufferData(gl.ARRAY_BUFFER, spacing, gl.DYNAMIC_DRAW);
  gl.enableVertexAttribArray(3);
  gl.vertexAttribPointer(3, 1, gl.FLOAT, false, 0, 0);
  gl.bindBuffer(gl.ARRAY_BUFFER, positionBuffer);
  gl.bufferData(gl.ARRAY_BUFFER, positions, gl.DYNAMIC_DRAW);
  gl.enableVertexAttribArray(0);
  gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
  gl.bindBuffer(gl.ARRAY_BUFFER, colorBuffer);
  gl.bufferData(gl.ARRAY_BUFFER, colors, gl.DYNAMIC_DRAW);
  gl.enableVertexAttribArray(1);
  gl.vertexAttribPointer(1, 3, gl.FLOAT, false, 0, 0);
  if (flows.length > 0) {
    gl.bindBuffer(gl.ARRAY_BUFFER, flowBuffer);
    gl.bufferData(gl.ARRAY_BUFFER, flows, gl.DYNAMIC_DRAW);
    gl.enableVertexAttribArray(2);
    gl.vertexAttribPointer(2, 2, gl.FLOAT, false, 0, 0);
  } else {
    gl.disableVertexAttribArray(2);
  }
}

// How far each home is from its nearest neighbor, along whichever axis separates them more, because
// homes and rings are square. Homes never move, so a circuit is measured once.
function spacingOf(circuitId, points) {
  if (measured?.circuitId === circuitId && measured.spacing.length === points.length && measured.x === points[0]?.x) return measured.spacing;
  const spacing = new Float32Array(points.length).fill(CITY_SPACING);
  const order = points.map((_, i) => i).sort((a, b) => points[a].x - points[b].x);
  for (let i = 0; i < order.length; i++) {
    const home = points[order[i]];
    for (let j = i + 1; j < order.length; j++) {
      const other = points[order[j]];
      const across = other.x - home.x;
      if (across > CITY_SPACING) break;
      const distance = Math.max(across, Math.abs(other.y - home.y));
      spacing[order[i]] = Math.min(spacing[order[i]], distance);
      spacing[order[j]] = Math.min(spacing[order[j]], distance);
    }
  }
  measured = { circuitId, spacing, typical: typicalOf(spacing), x: points[0]?.x };
  return spacing;
}

// Three homes in four are at least this far from their neighbor. One size, drawn from it, suits every home.
function typicalOf(spacing) {
  return Float32Array.from(spacing).sort()[Math.floor(spacing.length / 4)] ?? CITY_SPACING;
}

// Zero until most homes have room for a ring. A few rings among many plain homes just look like bigger homes.
function ringSize(typical, scale) {
  const size = Math.min(MAX_RING_PX, typical * RING_SHARE * scale);
  return size < MIN_RING_PX ? 0 : size;
}

function circuitRings() {
  return selectedCircuit == null ? 0 : ringSize(measured?.typical ?? CITY_SPACING, view.zoom * gl.canvas.width);
}

function useView(target, pointSize, spread = 0) {
  gl.useProgram(target);
  gl.uniform2f(gl.getUniformLocation(target, "u_center"), view.x, view.y);
  gl.uniform1f(gl.getUniformLocation(target, "u_zoom"), view.zoom);
  gl.uniform1f(gl.getUniformLocation(target, "u_pointSize"), pointSize);
  gl.uniform1f(gl.getUniformLocation(target, "u_spread"), spread * view.zoom * gl.canvas.width);
}

// Rings around a circuit's homes, or a pulse on the city's called homes.
function drawRipples(now, size) {
  if (rippleCount === 0) return;
  useView(rippleProgram, size, RING_SHARE);
  gl.uniform1i(gl.getUniformLocation(rippleProgram, "u_vpp"), selectedCircuit == null ? 1 : 0);
  gl.uniform1f(gl.getUniformLocation(rippleProgram, "u_time"), ripplesOff() ? 1 : (now / 1000) % 1000);
  setColor(rippleProgram, "u_ringOut", rgb(theme.ringOut));
  setColor(rippleProgram, "u_ringIn", rgb(theme.ringIn));
  setColor(rippleProgram, "u_pulse", rgb(theme.pulse));
  gl.enable(gl.BLEND);
  gl.drawArrays(gl.POINTS, 0, visibleCount);
  gl.disable(gl.BLEND);
}

function draw(now) {
  if (!gl || !program) return;
  advanceTween(now);
  lastDraw = now;
  const width = gl.canvas.width;
  gl.viewport(0, 0, width, gl.canvas.height);
  gl.clearColor(...rgb(theme.clear), 1);
  gl.clear(gl.COLOR_BUFFER_BIT);
  drawGround(now);
  drawPlots();
  const typical = selectedCircuit == null ? null : measured?.typical ?? CITY_SPACING;
  if (circuitRings() > 0) drawRipples(now, circuitRings());

  // Every home is the same size. In a circuit it follows how tightly the homes are packed.
  const pointSize = typical === null
    ? Math.min(7, Math.max(1, width * 0.7 * view.zoom / Math.sqrt(Math.max(1, pointCount))))
    : Math.min(10, Math.max(4, typical * HOME_SHARE * view.zoom * width));
  useView(program, pointSize);
  gl.drawArrays(gl.POINTS, 0, visibleCount);
  if (selectedCircuit == null) {
    drawRipples(now, pointSize);
    useView(program, pointSize);
  }
  if (highlighted >= 0) {
    gl.uniform1f(gl.getUniformLocation(program, "u_pointSize"), Math.max(9, pointSize + 3));
    gl.drawArrays(gl.POINTS, highlighted, 1);
  }

  animate();
}

// Runs only while something moves, so an idle city overview costs nothing between broadcasts.
function animate() {
  if (frame || !(tween || (skyFade !== null && replayFrame === null) || (rippleCount > 0 && !ripplesOff() && (selectedCircuit == null || circuitRings() > 0)))) return;
  frame = requestAnimationFrame(now => {
    frame = 0;
    // Ripples do not need more than 30 frames a second.
    if (tween || now - lastDraw >= 32) draw(now);
    else animate();
  });
}

function advanceTween(now) {
  if (!tween) return;
  const t = Math.min(1, Math.max(0, (now - tween.start) / TWEEN_MS));
  const eased = t * t * (3 - 2 * t);
  view.zoom = tween.zoom * Math.pow(zoom / tween.zoom, eased);
  // Follow the zoom, so the destination stays on screen the whole way in.
  const ratio = tween.zoom / zoom;
  const k = Math.abs(1 - ratio) < 0.001 ? eased : (1 - tween.zoom / view.zoom) / (1 - ratio);
  view.x = tween.x + (centerX - tween.x) * k;
  view.y = tween.y + (centerY - tween.y) * k;
  if (t === 1) {
    tween = null;
    snapView();
  }
}

function snapView() {
  tween = null;
  view = { x: centerX, y: centerY, zoom };
}

function easeView() {
  if (motionOff()) snapView();
  else tween = { ...view, start: performance.now() };
}

function indexPoints(points) {
  circuits = new Map();
  homePositions = new Map();
  for (const point of points) {
    let circuit = circuits.get(point.circuitId);
    if (!circuit) {
      circuit = { points: [], minX: point.x, maxX: point.x, minY: point.y, maxY: point.y };
      circuits.set(point.circuitId, circuit);
    }
    circuit.points.push(point);
    circuit.minX = Math.min(circuit.minX, point.x);
    circuit.maxX = Math.max(circuit.maxX, point.x);
    circuit.minY = Math.min(circuit.minY, point.y);
    circuit.maxY = Math.max(circuit.maxY, point.y);
    if (point.homeId != null) {
      homePositions.set(point.homeId, point);
    }
  }
  const ids = [...circuits.keys()].sort((a, b) => a - b);
  const serial = ids.join(",");
  if (circuitSelect && serial !== circuitIds) {
    circuitIds = serial;
    circuitSelect.replaceChildren(new Option("All circuits", ""));
    for (const id of ids) {
      circuitSelect.add(new Option(`Circuit ${id}`, id));
    }
    circuitSelect.value = selectedCircuit ?? "";
  }
}

function updateSelectionLabel() {
  const label = document.getElementById("fleet-map-selection");
  if (!label) return;
  const selection = selectedCircuit == null ? null : circuits.get(selectedCircuit);
  label.textContent = selection
    ? `Circuit ${selectedCircuit} · Homes: ${selection.points.length.toLocaleString()} · Zoom: ${zoom.toFixed(1)}×${selectedHome == null ? "" : ` · Home ${selectedHome}`}`
    : `City overview · Zoom: ${zoom.toFixed(1)}× · Click a home or pick a circuit`;
  if (canvas) {
    canvas.dataset.selectedHome = selectedHome ?? "";
    canvas.dataset.selectedCircuit = selectedCircuit ?? "";
  }
}

function redraw() {
  if (latestSnapshot) render(latestSnapshot, false);
}

function moved() {
  snapView();
  draw(performance.now());
  updateSelectionLabel();
}

function fitCircuit(circuitId) {
  const bounds = circuits.get(circuitId);
  if (!bounds) return;
  centerX = (bounds.minX + bounds.maxX) / 2;
  centerY = (bounds.minY + bounds.maxY) / 2;
  zoom = Math.min(50, 0.86 / Math.max(bounds.maxX - bounds.minX, bounds.maxY - bounds.minY, 0.02));
}

export function focusSelection(circuitId, homeId) {
  const changedCircuit = selectedCircuit !== circuitId;
  selectedCircuit = circuitId;
  selectedHome = homeId;
  if (circuitId == null) {
    zoom = 1;
    centerX = centerY = 0.5;
  } else if (changedCircuit || homeId == null) {
    fitCircuit(circuitId);
  }
  if (homeId != null && homePositions.has(homeId)) {
    const home = homePositions.get(homeId);
    if (replayFrame === null) {
      // Move right in: the home's power-flow diagram opens here.
      fitCircuit(circuitId);
      homeZoom = zoom = Math.min(MAX_ZOOM / 4, zoom * 6);
      centerX = home.x;
      centerY = home.y;
    }
    // Keep a list-selected home in view, including after the operator has panned.
    if (Math.abs(home.x - centerX) * zoom > 0.45 || Math.abs(home.y - centerY) * zoom > 0.45) {
      centerX = home.x;
      centerY = home.y;
    }
  }
  if (circuitSelect) circuitSelect.value = circuitId ?? "";
  easeView();
  updateLegend();
  redraw();
}

function choose(circuitId, homeId) {
  focusSelection(circuitId, homeId);
  if (replayFrame !== null) return;
  receiver?.invokeMethodAsync("SelectHomeAsync", circuitId, homeId)
    .catch(error => console.error("fleet-map: selection failed", error));
}

function selectCircuit() {
  choose(circuitSelect.value ? Number(circuitSelect.value) : null, null);
}

function setZoom(scale, x = 0.5, y = 0.5) {
  const next = Math.max(1, Math.min(MAX_ZOOM, zoom * scale));
  if (selectedHome != null && replayFrame === null && next < homeZoom * 0.7) {
    choose(selectedCircuit, null); // zooming back out leaves the home
    return;
  }
  centerX += (x - 0.5) * (1 / zoom - 1 / next);
  centerY += (y - 0.5) * (1 / zoom - 1 / next);
  zoom = next;
  moved();
}

function zoomMore() { setZoom(1.5); }
function zoomLess() { setZoom(1 / 1.5); }
function resetMap() { choose(null, null); }

function screenPoint(event) {
  const bounds = canvas.getBoundingClientRect();
  return { x: (event.clientX - bounds.left) / bounds.width, y: (event.clientY - bounds.top) / bounds.height };
}

function wheel(event) {
  event.preventDefault();
  const { x, y } = screenPoint(event);
  setZoom(Math.exp(-event.deltaY * 0.002), x, y);
}

function pointerDown(event) {
  if (event.button !== 0) return;
  pointer = { id: event.pointerId, x: event.clientX, y: event.clientY, moved: false };
  canvas.setPointerCapture(event.pointerId);
}

function pointerMove(event) {
  if (!pointer || pointer.id !== event.pointerId) return;
  const dx = event.clientX - pointer.x;
  const dy = event.clientY - pointer.y;
  if (!pointer.moved && Math.hypot(dx, dy) < 4) return;
  pointer.moved = true;
  const bounds = canvas.getBoundingClientRect();
  centerX -= dx / bounds.width / zoom;
  centerY -= dy / bounds.height / zoom;
  pointer.x = event.clientX;
  pointer.y = event.clientY;
  moved();
}

function pointerUp(event) {
  if (!pointer || pointer.id !== event.pointerId) return;
  const dragged = pointer.moved;
  pointer = null;
  if (dragged) return;
  const { x, y } = screenPoint(event);
  const bounds = canvas.getBoundingClientRect();
  const points = selectedCircuit == null ? latestSnapshot?.points ?? [] : circuits.get(selectedCircuit)?.points ?? [];
  let closest = null;
  let distance = 16;
  for (const point of points) {
    const px = (point.x - centerX) * zoom + 0.5;
    const py = (point.y - centerY) * zoom + 0.5;
    const d = Math.hypot((px - x) * bounds.width, (py - y) * bounds.height);
    if (d < distance) {
      closest = point;
      distance = d;
    }
  }
  if (closest) {
    choose(closest.circuitId, selectedCircuit == null && zoom < 2 ? null : closest.homeId);
  }
}

function pointerCancel() { pointer = null; }

export async function startFleetMap(canvasId, hubPath, selectionReceiver) {
  status = document.getElementById("fleet-map-status");
  modeSelect = document.getElementById("fleet-map-mode");
  circuitSelect = document.getElementById("fleet-map-circuit");
  zoomIn = document.getElementById("fleet-map-zoom-in");
  zoomOut = document.getElementById("fleet-map-zoom-out");
  reset = document.getElementById("fleet-map-reset");
  cloudToggle = document.getElementById("fleet-map-clouds");
  receiver = selectionReceiver;
  updateCloudToggle();
  theme = activeTheme();
  updateLegend();
  window.addEventListener("themechange", changeTheme);
  modeSelect?.addEventListener("change", changeMode);
  circuitSelect?.addEventListener("change", selectCircuit);
  zoomIn?.addEventListener("click", zoomMore);
  zoomOut?.addEventListener("click", zoomLess);
  reset?.addEventListener("click", resetMap);
  cloudToggle?.addEventListener("click", toggleClouds);

  try {
    initGl(canvasId);
    if (!gl || !program) {
      status.textContent = "Map: WebGL2 unavailable";
      return;
    }
    canvas.addEventListener("wheel", wheel, { passive: false });
    canvas.addEventListener("pointerdown", pointerDown);
    canvas.addEventListener("pointermove", pointerMove);
    canvas.addEventListener("pointerup", pointerUp);
    canvas.addEventListener("pointercancel", pointerCancel);

    connection = new signalR.HubConnectionBuilder()
      .withUrl(hubPath)
      .withAutomaticReconnect()
      .build();
    connection.on("mapUpdate", (snapshot) => {
      lastLiveSnapshot = snapshot;
      if (replayFrame === null) render(snapshot);
    });
    connection.onreconnecting(() => status.textContent = "Map data: reconnecting…");
    connection.onclose(() => status.textContent = "Map data: disconnected");
    await connection.start();
  } catch (error) {
    status.textContent = "Map data: connection failed";
    console.error("fleet-map: could not connect to the dashboard hub.", error);
  }
}

function updateLegend() {
  const legend = document.getElementById("fleet-map-legend");
  if (!legend) return;
  const keys = colorMode === "dispatch"
    ? [[theme.called, "On a VPP call"], [theme.eligible, "Eligible"], [theme.unknown, "Other"]]
    : colorMode === "stress"
      ? [[theme.overloaded, "Overloaded"], [theme.withinLimits, "Normal"]]
      : [[`linear-gradient(90deg, ${theme.using}, ${theme.usingMore})`, "Using power (purple = high)"], [theme.sending, "Sending power"], [theme.unknown, "No reading"]];
  keys.push(...(selectedCircuit == null
    ? [[theme.pulse, "Pulsing = on a VPP call"]]
    : [[theme.ringOut, "Ripples out = sending (zoomed in)"], [theme.ringIn, "Ripples in = using"]]));
  legend.replaceChildren(...keys.map(([color, name]) => {
    const item = document.createElement("span");
    const swatch = document.createElement("i");
    swatch.className = "swatch";
    swatch.style.background = color;
    item.append(swatch, name);
    return item;
  }));
}

function changeMode() {
  colorMode = modeSelect.value;
  updateLegend();
  if (latestSnapshot) {
    redraw();
  }
}

export async function stopFleetMap() {
  cancelAnimationFrame(frame);
  frame = 0;
  rippleCount = 0;
  still = false;
  skyShown = cloudy = false;
  skyFade = null;
  tween = null;
  window.removeEventListener("themechange", changeTheme);
  modeSelect?.removeEventListener("change", changeMode);
  circuitSelect?.removeEventListener("change", selectCircuit);
  zoomIn?.removeEventListener("click", zoomMore);
  zoomOut?.removeEventListener("click", zoomLess);
  reset?.removeEventListener("click", resetMap);
  cloudToggle?.removeEventListener("click", toggleClouds);
  canvas?.removeEventListener("wheel", wheel);
  canvas?.removeEventListener("pointerdown", pointerDown);
  canvas?.removeEventListener("pointermove", pointerMove);
  canvas?.removeEventListener("pointerup", pointerUp);
  canvas?.removeEventListener("pointercancel", pointerCancel);
  receiver = null;
  if (connection) {
    await connection.stop();
    connection = null;
  }
}

export async function setReplayFrame(time) {
  replayFrame = time;
  updateCloudToggle();
  if (time === null) {
    if (lastLiveSnapshot) render(lastLiveSnapshot);
    return;
  }
  const result = await fetch(`/replay/frames/${time}/map`);
  if (result.ok && replayFrame === time) {
    const snapshot = await result.json();
    if (replayFrame === time) render(snapshot);
  }
}

// Exposed for a Playwright/manual smoke test to render a known snapshot without a live hub.
window.__fleetMapRenderForTest = render;
window.__fleetMapTerrainDrawsForTest = () => terrainDraws;
window.__fleetMapPointCountForTest = () => pointCount;
window.__fleetMapDataCountForTest = () => dataPointCount;
window.__fleetMapMeasuredCountForTest = () => measuredPointCount;
window.__fleetMapRippleCountForTest = () => rippleCount;
// Pairs of these homes whose rings, at their widest, would touch on screen at the current zoom.
window.__fleetMapRingOverlapsForTest = points => {
  const scale = zoom * canvas.width;
  const spacing = spacingOf("test", points);
  const ring = ringSize(typicalOf(spacing), scale);
  const size = Array.from(spacing, own => ring === 0 || own * RING_SHARE * scale < ring ? 0 : ring);
  let overlaps = 0;
  for (let i = 0; i < points.length; i++) {
    for (let j = i + 1; j < points.length; j++) {
      const apart = Math.max(Math.abs(points[i].x - points[j].x), Math.abs(points[i].y - points[j].y)) * scale;
      if (size[i] && size[j] && apart < (size[i] + size[j]) / 2) overlaps++;
    }
  }
  return overlaps;
};
window.__fleetMapReadyForTest = () => !!(gl && program);
window.__fleetMapScreenPointForTest = homeId => {
  const point = homePositions.get(homeId);
  if (!point || !canvas) return null;
  const bounds = canvas.getBoundingClientRect();
  return { x: ((point.x - centerX) * zoom + 0.5) * bounds.width,
    y: ((point.y - centerY) * zoom + 0.5) * bounds.height };
};
