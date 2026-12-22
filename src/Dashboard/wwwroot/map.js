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

const VERTEX_SHADER = `#version 300 es
  layout(location = 0) in vec2 a_position;
  layout(location = 1) in vec3 a_color;
  uniform float u_pointSize;
  out vec3 v_color;
  void main() {
    // a_position is in [0, 1] x [0, 1]; clip space is [-1, 1] with Y flipped.
    vec2 clip = a_position * 2.0 - 1.0;
    gl_Position = vec4(clip.x, -clip.y, 0.0, 1.0);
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

function initGl(canvasId) {
  canvas = document.getElementById(canvasId);
  gl = canvas.getContext("webgl2");
  if (!gl) {
    console.error("fleet-map: WebGL2 is not available in this browser.");
    return;
  }

  const vertexShader = compileShader(gl, gl.VERTEX_SHADER, VERTEX_SHADER);
  const fragmentShader = compileShader(gl, gl.FRAGMENT_SHADER, FRAGMENT_SHADER);
  program = gl.createProgram();
  gl.attachShader(program, vertexShader);
  gl.attachShader(program, fragmentShader);
  gl.linkProgram(program);
  if (!gl.getProgramParameter(program, gl.LINK_STATUS)) {
    throw new Error(`Program link failed: ${gl.getProgramInfoLog(program)}`);
  }

  positionBuffer = gl.createBuffer();
  colorBuffer = gl.createBuffer();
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

  if (point.netLoadKw == null) {
    return [0.35, 0.35, 0.35];
  }

  const load = Math.max(-10, Math.min(10, point.netLoadKw)) / 10; // normalize to [-1, 1]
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
  const visible = selectedCircuit == null ? points : (circuits.get(selectedCircuit)?.points ?? []);
  const positions = new Float32Array(visible.length * 2);
  const colors = new Float32Array(visible.length * 3);
  let highlighted = -1;
  for (let i = 0; i < visible.length; i++) {
    const point = visible[i];
    positions[(i * 2) + 0] = (point.x - centerX) * zoom + 0.5;
    positions[(i * 2) + 1] = (point.y - centerY) * zoom + 0.5;
    const [r, g, b] = colorFor(point);
    colors[(i * 3) + 0] = r;
    colors[(i * 3) + 1] = g;
    colors[(i * 3) + 2] = b;
    if (selectedHome != null && point.homeId === selectedHome) {
      highlighted = i;
      colors.set([1, 0.75, 0.35], i * 3);
    }
  }

  gl.viewport(0, 0, gl.canvas.width, gl.canvas.height);
  gl.clear(gl.COLOR_BUFFER_BIT);
  gl.useProgram(program);
  const pointSize = Math.min(7, Math.max(1, gl.canvas.width * 0.7 * zoom / Math.sqrt(Math.max(1, pointCount))));
  gl.uniform1f(gl.getUniformLocation(program, "u_pointSize"), pointSize);

  gl.bindBuffer(gl.ARRAY_BUFFER, positionBuffer);
  gl.bufferData(gl.ARRAY_BUFFER, positions, gl.DYNAMIC_DRAW);
  gl.enableVertexAttribArray(0);
  gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);

  gl.bindBuffer(gl.ARRAY_BUFFER, colorBuffer);
  gl.bufferData(gl.ARRAY_BUFFER, colors, gl.DYNAMIC_DRAW);
  gl.enableVertexAttribArray(1);
  gl.vertexAttribPointer(1, 3, gl.FLOAT, false, 0, 0);

  gl.drawArrays(gl.POINTS, 0, visible.length);
  if (highlighted >= 0) {
    gl.uniform1f(gl.getUniformLocation(program, "u_pointSize"), Math.max(9, pointSize + 3));
    gl.drawArrays(gl.POINTS, highlighted, 1);
  }
  if (status) {
    status.textContent = `${replayFrame === null ? "" : "Replay · "}${pointCount.toLocaleString()} homes · ${measuredPointCount.toLocaleString()} metered · ${(dataPointCount - measuredPointCount).toLocaleString()} estimated · t=${snapshot.simTimeSeconds}s`;
  }
  updateSelectionLabel();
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
    // Keep a list-selected home in view, including after the operator has panned.
    if (Math.abs(home.x - centerX) * zoom > 0.45 || Math.abs(home.y - centerY) * zoom > 0.45) {
      centerX = home.x;
      centerY = home.y;
    }
  }
  if (circuitSelect) circuitSelect.value = circuitId ?? "";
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
  const next = Math.max(1, Math.min(100, zoom * scale));
  centerX += (x - 0.5) * (1 / zoom - 1 / next);
  centerY += (y - 0.5) * (1 / zoom - 1 / next);
  zoom = next;
  redraw();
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
  redraw();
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

function changeMode() {
  colorMode = modeSelect.value;
  const legend = document.getElementById("fleet-map-legend");
  if (legend) {
    legend.textContent = colorMode === "dispatch"
      ? "Under dispatch (amber) · Eligible (green) · Other (gray)"
      : colorMode === "stress"
        ? "Constrained (red) · Unconstrained (blue)"
        : "Draw (blue-purple) · Export (green) · Unknown (gray)";
  }
  if (latestSnapshot) {
    redraw();
  }
}

export async function stopFleetMap() {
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
window.__fleetMapReadyForTest = () => !!(gl && program);
window.__fleetMapScreenPointForTest = homeId => {
  const point = homePositions.get(homeId);
  if (!point || !canvas) return null;
  const bounds = canvas.getBoundingClientRect();
  return { x: ((point.x - centerX) * zoom + 0.5) * bounds.width,
    y: ((point.y - centerY) * zoom + 0.5) * bounds.height };
};
