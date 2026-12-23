// Pointer read-out for the day chart. Runs in the browser so it follows the pointer without a
// round trip to the server. The points travel in the chart's data-points attribute.
const NAMES = ["City use", "Solar", "VPP", "Batteries on their own", "Grid"];
const VIEW_WIDTH = 1000;

export function attach(stage) {
  const tip = stage.querySelector(".chart-tip");
  const crosshair = stage.querySelector(".crosshair");

  stage.addEventListener("pointermove", event => {
    const points = JSON.parse(stage.dataset.points || "[]");
    if (points.length === 0) return;
    const bounds = stage.querySelector("svg").getBoundingClientRect();
    const x = (event.clientX - bounds.left) / bounds.width * VIEW_WIDTH;
    let nearest = points[0];
    for (const point of points) {
      if (Math.abs(point[0] - x) < Math.abs(nearest[0] - x)) nearest = point;
    }

    crosshair.setAttribute("x1", nearest[0]);
    crosshair.setAttribute("x2", nearest[0]);
    crosshair.classList.add("shown");
    const heading = document.createElement("strong");
    heading.textContent = nearest[1];
    const rows = NAMES.map((name, index) => [name, `${nearest[index + 2]} kW`]);
    if (nearest[7]) rows.push(["Sunlight", nearest[7]]);
    tip.replaceChildren(heading, ...rows.map(([name, text]) => {
      const row = document.createElement("div");
      const value = document.createElement("b");
      value.textContent = text;
      row.append(name, value);
      return row;
    }));
    tip.hidden = false;
    const left = nearest[0] / VIEW_WIDTH * bounds.width;
    tip.style.left = `${left > bounds.width / 2 ? left - tip.offsetWidth - 12 : left + 12}px`;
  });

  stage.addEventListener("pointerleave", () => {
    tip.hidden = true;
    crosshair.classList.remove("shown");
  });
}
