// PLAN-phase2.md 4's WebGL map. Plain WebGL2, no MapLibre/deck.gl basemap - decision 0069:
// nothing in this solution has ever recorded a home's real coordinates, so rendering a real
// basemap under synthetic positions would look like real Spokane geography while being
// invented. Points come from Dashboard's own SignalR hub (decision 0069's server-side
// downsampling), at the hub's own fixed broadcast rate - this file never polls anything itself.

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
let homeSpacing = 0;
let homeZoom = 1;
let localStart = null; // the local time at sim second zero, as if it were UTC

// The sunlight field moving over the ground: two textures, faded from the older to the newer.
let groundProgram = null;
let skyTextures = null;
let skyLight = [0, 0];
let skyShown = false;
let skyFade = null;

const SKY_FADE_MS = 900;
const MAX_ZOOM = 400;
const TWEEN_MS = 500;
const IDLE_KW = 0.05;
// Beyond this, homes are too small on screen for a ripple around each to be readable.
const MAX_PULSING_CITY = 20000;
const reducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)");

// Without a graphics card (some virtual machines and remote desktops) the processor draws every
// frame, and constant motion starves the rest of the page. Show the same picture, still.
let softwareRendering = false;
function motionOff() { return reducedMotion.matches || softwareRendering; }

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

// The whole map as one rectangle, lit by the sun except where a cloud is in the way.
const GROUND_VERTEX_SHADER = `#version 300 es
  ${VIEW_TRANSFORM}
  out vec2 v_place;
  void main() {
    v_place = vec2(gl_VertexID & 1, gl_VertexID >> 1);
    gl_Position = toClip(v_place);
  }
`;

const GROUND_FRAGMENT_SHADER = `#version 300 es
  precision mediump float;
  uniform sampler2D u_before;
  uniform sampler2D u_after;
  uniform vec2 u_light;
  uniform float u_fade;
  in vec2 v_place;
  out vec4 outColor;
  void main() {
    float sun = mix(texture(u_before, v_place).r * u_light.x, texture(u_after, v_place).r * u_light.y, u_fade);
    outColor = vec4(mix(vec3(0.05, 0.055, 0.08), vec3(0.235, 0.215, 0.15), sun), 1.0);
  }
`;

// a_flow.x is signed strength in [-1, 1] (positive draws, decision 0001); a_flow.y staggers homes.
const RIPPLE_VERTEX_SHADER = `#version 300 es
  layout(location = 0) in vec2 a_position;
  layout(location = 2) in vec2 a_flow;
  ${VIEW_TRANSFORM}
  out vec2 v_flow;
  void main() {
    gl_Position = a_flow.x == 0.0 ? vec4(2.0, 2.0, 2.0, 1.0) : toClip(a_position);
    gl_PointSize = u_pointSize;
    v_flow = a_flow;
  }
`;

// Rings leave a home that is sending power out and close in on one that is drawing it.
const RIPPLE_FRAGMENT_SHADER = `#version 300 es
  precision highp float;
  uniform float u_time;
  uniform bool u_vpp;
  uniform float u_pointSize;
  in vec2 v_flow;
  out vec4 outColor;
  void main() {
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
      alpha += (1.0 - smoothstep(0.0, 4.0 / u_pointSize, abs(d - radius))) * fade;
    }
    vec3 color = u_vpp ? vec3(0.1, 0.8, 1.0) : sending ? vec3(0.25, 0.9, 0.45) : vec3(0.35, 0.7, 1.0);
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
  skyTextures = [gl.createTexture(), gl.createTexture()];

  positionBuffer = gl.createBuffer();
  colorBuffer = gl.createBuffer();
  flowBuffer = gl.createBuffer();
  gl.blendFuncSeparate(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
  gl.clearColor(0.08, 0.08, 0.1, 1.0);
}

// Positive draws from the grid, negative exports (decision 0001).
function colorFor(point) {
  if (colorMode === "stress") {
    return point.circuitConstrained ? [0.9, 0.25, 0.25] : [0.25, 0.65, 0.85];
  }

  if (colorMode === "dispatch") {
    if (point.underDispatch) {
      return [0.95, 0.65, 0.2];
    }

    return point.eligible ? [0.25, 0.75, 0.65] : [0.35, 0.35, 0.35];
  }

  const kw = loadOf(point);
  if (kw == null) {
    return [0.35, 0.35, 0.35];
  }

  const load = Math.max(-10, Math.min(10, kw)) / 10; // normalize to [-1, 1]
  if (load >= 0) {
    return [0.2 + (0.6 * load), 0.6, 0.9]; // drawing power: warmer as load increases
  }

  return [0.2, 0.6 + (0.3 * -load), 0.4]; // exporting: greener as export increases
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
  upload(points);
  draw(performance.now());
  if (status) {
    status.dataset.simTime = snapshot.simTimeSeconds;
    status.textContent = `${replayFrame === null ? "" : "Replay · "}${pointCount.toLocaleString()} homes · ${measuredPointCount.toLocaleString()} metered · ${(dataPointCount - measuredPointCount).toLocaleString()} estimated · ${timeLabel(snapshot.simTimeSeconds)}`;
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
    skyShown = false;
    draw(performance.now());
    return;
  }

  const first = !skyShown;
  const bytes = Uint8Array.from(atob(field), character => character.charCodeAt(0));
  if (canvas) canvas.dataset.sunlight = (bytes.reduce((sum, value) => sum + value, 0) / bytes.length / 255).toFixed(2);
  skyTextures.reverse();
  skyLight = [skyLight[1], light];
  for (const texture of first ? skyTextures : [skyTextures[1]]) {
    gl.bindTexture(gl.TEXTURE_2D, texture);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.R8, columns, columns, 0, gl.RED, gl.UNSIGNED_BYTE, bytes);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
  }

  skyShown = true;
  skyFade = first || motionOff() ? null : performance.now();
  draw(performance.now());
}

function drawGround(now) {
  // A replay frame does not record its sky, and today's would be the wrong one.
  if (!skyShown || replayFrame !== null) return;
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
  gl.uniform2f(gl.getUniformLocation(groundProgram, "u_light"), skyLight[0], skyLight[1]);
  gl.uniform1f(gl.getUniformLocation(groundProgram, "u_fade"), fade);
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
      colors.set([1, 0.75, 0.35], i * 3);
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

  const bounds = circuits.get(selectedCircuit);
  const side = Math.ceil(Math.sqrt(visible.length));
  homeSpacing = bounds && side > 1 ? (bounds.maxX - bounds.minX) / (side - 1) : 0.05;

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

function useView(target, pointSize) {
  gl.useProgram(target);
  gl.uniform2f(gl.getUniformLocation(target, "u_center"), view.x, view.y);
  gl.uniform1f(gl.getUniformLocation(target, "u_zoom"), view.zoom);
  gl.uniform1f(gl.getUniformLocation(target, "u_pointSize"), pointSize);
}

function draw(now) {
  if (!gl || !program) return;
  advanceTween(now);
  lastDraw = now;
  const width = gl.canvas.width;
  gl.viewport(0, 0, width, gl.canvas.height);
  gl.clear(gl.COLOR_BUFFER_BIT);
  drawGround(now);
  if (rippleCount > 0) {
    const largest = gl.getParameter(gl.ALIASED_POINT_SIZE_RANGE)[1];
    useView(rippleProgram, Math.min(largest, 160, Math.max(12, homeSpacing * view.zoom * width * 1.6)));
    gl.uniform1i(gl.getUniformLocation(rippleProgram, "u_vpp"), selectedCircuit == null ? 1 : 0);
    gl.uniform1f(gl.getUniformLocation(rippleProgram, "u_time"), motionOff() ? 1 : (now / 1000) % 1000);
    gl.enable(gl.BLEND);
    gl.drawArrays(gl.POINTS, 0, visibleCount);
    gl.disable(gl.BLEND);
  }

  const pointSize = Math.min(7, Math.max(1, width * 0.7 * view.zoom / Math.sqrt(Math.max(1, pointCount))));
  useView(program, pointSize);
  gl.drawArrays(gl.POINTS, 0, visibleCount);
  if (highlighted >= 0) {
    gl.uniform1f(gl.getUniformLocation(program, "u_pointSize"), Math.max(9, pointSize + 3));
    gl.drawArrays(gl.POINTS, highlighted, 1);
  }

  animate();
}

// Runs only while something moves, so an idle city overview costs nothing between broadcasts.
function animate() {
  if (frame || !(tween || (skyFade !== null && replayFrame === null) || (rippleCount > 0 && !motionOff()))) return;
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
    ? `Circuit ${selectedCircuit} · ${selection.points.length.toLocaleString()} homes · ${zoom.toFixed(1)}×${selectedHome == null ? "" : ` · Home ${selectedHome}`}`
    : `City overview · ${zoom.toFixed(1)}× · choose a circuit or click the map`;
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
  receiver = selectionReceiver;
  modeSelect?.addEventListener("change", changeMode);
  circuitSelect?.addEventListener("change", selectCircuit);
  zoomIn?.addEventListener("click", zoomMore);
  zoomOut?.addEventListener("click", zoomLess);
  reset?.addEventListener("click", resetMap);

  try {
    initGl(canvasId);
    if (!gl || !program) {
      status.textContent = "WebGL2 is unavailable.";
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
    connection.onreconnecting(() => status.textContent = "Reconnecting to fleet data…");
    connection.onclose(() => status.textContent = "Fleet data connection closed.");
    await connection.start();
  } catch (error) {
    status.textContent = "Fleet data connection failed.";
    console.error("fleet-map: could not connect to the dashboard hub.", error);
  }
}

function updateLegend() {
  const legend = document.getElementById("fleet-map-legend");
  if (!legend) return;
  const colors = colorMode === "dispatch"
    ? "Under dispatch (amber) · Eligible (green) · Other (gray)"
    : colorMode === "stress"
      ? "Constrained (red) · Unconstrained (blue)"
      : "Draw (blue-purple) · Export (green) · Unknown (gray)";
  legend.textContent = selectedCircuit == null ? `${colors} · Rippling (cyan): battery called by the VPP`
    : `${colors} · Ripples out (green): sending power · Ripples in (blue): drawing power, live`;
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
  skyShown = false;
  skyFade = null;
  tween = null;
  modeSelect?.removeEventListener("change", changeMode);
  circuitSelect?.removeEventListener("change", selectCircuit);
  zoomIn?.removeEventListener("click", zoomMore);
  zoomOut?.removeEventListener("click", zoomLess);
  reset?.removeEventListener("click", resetMap);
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
window.__fleetMapPointCountForTest = () => pointCount;
window.__fleetMapDataCountForTest = () => dataPointCount;
window.__fleetMapMeasuredCountForTest = () => measuredPointCount;
window.__fleetMapRippleCountForTest = () => rippleCount;
window.__fleetMapReadyForTest = () => !!(gl && program);
window.__fleetMapScreenPointForTest = homeId => {
  const point = homePositions.get(homeId);
  if (!point || !canvas) return null;
  const bounds = canvas.getBoundingClientRect();
  return { x: ((point.x - centerX) * zoom + 0.5) * bounds.width,
    y: ((point.y - centerY) * zoom + 0.5) * bounds.height };
};
