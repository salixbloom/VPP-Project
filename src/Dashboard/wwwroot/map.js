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

const VERTEX_SHADER = `#version 300 es
  layout(location = 0) in vec2 a_position;
  layout(location = 1) in vec3 a_color;
  out vec3 v_color;
  void main() {
    // a_position is in [0, 1] x [0, 1]; clip space is [-1, 1] with Y flipped.
    vec2 clip = a_position * 2.0 - 1.0;
    gl_Position = vec4(clip.x, -clip.y, 0.0, 1.0);
    gl_PointSize = 6.0;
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
  const canvas = document.getElementById(canvasId);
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

// Net load sign follows decision 0001: positive draws from the grid, negative exports. A
// constrained circuit's points render red regardless of load; an ineligible device renders dim.
function colorFor(point) {
  if (point.circuitConstrained) {
    return [0.85, 0.2, 0.2];
  }

  if (!point.eligible) {
    return [0.35, 0.35, 0.35];
  }

  const load = Math.max(-10, Math.min(10, point.netLoadKw)) / 10; // normalize to [-1, 1]
  if (load >= 0) {
    return [0.2 + (0.6 * load), 0.6, 0.9]; // drawing power: warmer as load increases
  }

  return [0.2, 0.6 + (0.3 * -load), 0.4]; // exporting: greener as export increases
}

function render(snapshot) {
  if (!gl || !program) {
    return;
  }

  const points = snapshot.points || [];
  pointCount = points.length;
  const positions = new Float32Array(pointCount * 2);
  const colors = new Float32Array(pointCount * 3);
  for (let i = 0; i < pointCount; i++) {
    const point = points[i];
    positions[(i * 2) + 0] = point.x;
    positions[(i * 2) + 1] = point.y;
    const [r, g, b] = colorFor(point);
    colors[(i * 3) + 0] = r;
    colors[(i * 3) + 1] = g;
    colors[(i * 3) + 2] = b;
  }

  gl.viewport(0, 0, gl.canvas.width, gl.canvas.height);
  gl.clear(gl.COLOR_BUFFER_BIT);
  gl.useProgram(program);

  gl.bindBuffer(gl.ARRAY_BUFFER, positionBuffer);
  gl.bufferData(gl.ARRAY_BUFFER, positions, gl.DYNAMIC_DRAW);
  gl.enableVertexAttribArray(0);
  gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);

  gl.bindBuffer(gl.ARRAY_BUFFER, colorBuffer);
  gl.bufferData(gl.ARRAY_BUFFER, colors, gl.DYNAMIC_DRAW);
  gl.enableVertexAttribArray(1);
  gl.vertexAttribPointer(1, 3, gl.FLOAT, false, 0, 0);

  gl.drawArrays(gl.POINTS, 0, pointCount);
}

export async function startFleetMap(canvasId, hubPath) {
  initGl(canvasId);

  connection = new signalR.HubConnectionBuilder()
    .withUrl(hubPath)
    .withAutomaticReconnect()
    .build();

  connection.on("mapUpdate", (snapshot) => render(snapshot));

  try {
    await connection.start();
  } catch (error) {
    console.error("fleet-map: could not connect to the dashboard hub.", error);
  }
}

export async function stopFleetMap() {
  if (connection) {
    await connection.stop();
    connection = null;
  }
}

// Exposed for a Playwright/manual smoke test to render a known snapshot without a live hub.
window.__fleetMapRenderForTest = render;
window.__fleetMapPointCountForTest = () => pointCount;
