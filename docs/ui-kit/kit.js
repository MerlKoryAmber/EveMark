// UI-kit: плитки, кнопки «Фильтры» и «Параметры», графики на чистом SVG. Без библиотек. См. README.md.
const Kit = (() => {
  const nf = new Intl.NumberFormat("ru-RU", { maximumFractionDigits: 0 });
  const num = v => nf.format(Number(v) || 0).replace(/[\u00a0\u202f]/g, " ");

  /** 1 446 000 000 → «1,45 млрд». Только для плиток и осей, в таблицах — точное число. */
  function short(v) {
    const n = Number(v) || 0;
    const a = Math.abs(n);
    const f = (x, unit) => new Intl.NumberFormat("ru-RU", { maximumSignificantDigits: 3 }).format(x) + unit;
    if (a >= 1e12) return f(n / 1e12, " трлн");
    if (a >= 1e9) return f(n / 1e9, " млрд");
    if (a >= 1e6) return f(n / 1e6, " млн");
    if (a >= 1e3) return f(n / 1e3, " тыс");
    return f(n, "");
  }

  function node(tag, cls, text) {
    const el = document.createElement(tag);
    if (cls) el.className = cls;
    if (text != null) el.textContent = text;
    return el;
  }

  /** items: [{label, value, sub, title}] */
  function cards(id, items) {
    document.getElementById(id).replaceChildren(...items.map(it => {
      const box = node("div", "stat");
      if (it.title) box.title = it.title;
      box.append(node("div", "stat-label", it.label), node("div", "stat-value", it.value), node("div", "stat-sub", it.sub || "\u00a0"));
      return box;
    }));
  }

  function remembered(key, fallback) {
    try {
      const v = localStorage.getItem(key);
      return v == null ? fallback : v === "1";
    } catch { return fallback; }
  }
  function remember(key, on) {
    try { localStorage.setItem(key, on ? "1" : "0"); } catch { /* приватное окно */ }
  }

  function filterBadges() {
    document.querySelectorAll("[data-filters]").forEach(btn => {
      const n = [...btn.closest(".view").querySelectorAll(".col-filter")]
        .filter(i => i.value.trim() && !i.closest("th").classList.contains("col-off")).length;
      btn.querySelector(".count")?.remove();
      if (n) btn.append(node("span", "count", String(n)));
    });
  }

  function init() {
    document.querySelectorAll("[data-filters]").forEach(btn => {
      const view = btn.closest(".view");
      const key = "ui-filters-" + view.id;
      const set = on => { view.classList.toggle("show-filters", on); btn.setAttribute("aria-pressed", String(on)); };
      set(remembered(key, false));
      btn.addEventListener("click", () => {
        const on = !view.classList.contains("show-filters");
        set(on);
        remember(key, on);
      });
    });
    document.querySelectorAll("[data-params]").forEach(btn => {
      const panel = document.getElementById(btn.dataset.params);
      const key = "ui-params-" + panel.id;
      const set = on => { panel.hidden = !on; btn.setAttribute("aria-pressed", String(on)); };
      set(remembered(key, innerHeight >= 860));
      btn.addEventListener("click", () => { set(panel.hidden); remember(key, !panel.hidden); });
    });
    document.addEventListener("input", filterBadges);
    document.addEventListener("click", () => setTimeout(filterBadges, 0));
  }

  // ---------- графики
  const NS = "http://www.w3.org/2000/svg";
  const PAD = { l: 58, r: 10, t: 8, b: 22 };
  const DAY = 86400000;
  function svgEl(tag, attrs) {
    const el = document.createElementNS(NS, tag);
    for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, v);
    return el;
  }
  const dayText = t => new Date(t).toLocaleDateString("ru-RU", { timeZone: "UTC", day: "2-digit", month: "2-digit" });

  function ticks(lo, hi, count) {
    const raw = (hi - lo) / count || 1;
    const mag = 10 ** Math.floor(Math.log10(raw));
    const step = [1, 2, 2.5, 5, 10].map(m => m * mag).find(s => s >= raw);
    const out = [];
    for (let v = Math.ceil(lo / step) * step; v <= hi + step * 1e-6; v += step) out.push(v);
    return out;
  }

  /** Общая рамка: оси, перекрестие, подсказка мышью и стрелками. points: [{t, ...}] по возрастанию. */
  function frame(host, { title, legend, points, lo, hi, height, rows, label, width = 460 }) {
    const W = width;
    host.className = title ? "chart" : "chart bare";
    host.replaceChildren(...(title ? [node("div", "chart-title", title)] : []));
    if (!points.length) {
      host.append(node("div", "chart-empty", "За эти дни данных нет"));
      return null;
    }
    if (legend) {
      const box = node("div", "chart-legend");
      for (const [name, color] of legend) {
        const item = node("span");
        const key = node("i");
        key.style.setProperty("--c", color);
        item.append(key, name);
        box.append(item);
      }
      host.append(box);
    }
    const t0 = points[0].t;
    const t1 = points.at(-1).t;
    const half = points.length > 1 ? 0 : DAY;
    const x = t => PAD.l + 8 + (t - t0 + half) / (t1 - t0 + 2 * half || 1) * (W - PAD.l - PAD.r - 16);
    const y = v => PAD.t + (hi - v) / (hi - lo || 1) * (height - PAD.t - PAD.b);
    const svg = svgEl("svg", { viewBox: `0 0 ${W} ${height}`, role: "img", tabindex: "0", "aria-label": label });
    for (const v of ticks(lo, hi, 3)) {
      svg.append(svgEl("line", { class: "grid", x1: PAD.l, x2: W - PAD.r, y1: y(v), y2: y(v) }));
      const tx = svgEl("text", { x: PAD.l - 8, y: y(v) + 4, "text-anchor": "end" });
      tx.textContent = short(v);
      svg.append(tx);
    }
    const every = Math.max(1, Math.ceil((t1 - t0) / DAY / Math.max(2, Math.floor((W - PAD.l) / 80))));
    for (let t = t1; t >= t0; t -= every * DAY) {
      const tx = svgEl("text", { x: x(t), y: height - 5, "text-anchor": "middle" });
      tx.textContent = dayText(t);
      svg.append(tx);
    }
    const plot = svgEl("g", {});
    const cross = svgEl("line", { class: "cross", y1: PAD.t, y2: height - PAD.b, visibility: "hidden" });
    svg.append(plot, cross);
    const tip = node("div", "chart-tip");
    tip.hidden = true;
    host.append(svg, tip);
    let at = -1;
    const show = i => {
      at = i;
      const p = points[i];
      cross.setAttribute("x1", x(p.t));
      cross.setAttribute("x2", x(p.t));
      cross.setAttribute("visibility", "visible");
      tip.replaceChildren(node("div", "", dayText(p.t)), ...rows(p).map(([name, value, color]) => {
        const row = node("div");
        const key = node("i");
        key.style.setProperty("--c", color);
        row.append(key, node("b", "", value), " " + name);
        return row;
      }));
      tip.hidden = false;
      const box = svg.getBoundingClientRect();
      const own = host.getBoundingClientRect();
      const px = box.left - own.left + x(p.t) / W * box.width;
      tip.style.top = box.top - own.top + 2 + "px";
      tip.style.left = Math.max(4, px > host.clientWidth / 2 ? px - tip.offsetWidth - 12 : px + 12) + "px";
    };
    const hide = () => { at = -1; tip.hidden = true; cross.setAttribute("visibility", "hidden"); };
    svg.addEventListener("pointermove", e => {
      const box = svg.getBoundingClientRect();
      const mx = (e.clientX - box.left) / box.width * W;
      let best = 0;
      points.forEach((p, i) => { if (Math.abs(x(p.t) - mx) < Math.abs(x(points[best].t) - mx)) best = i; });
      show(best);
    });
    svg.addEventListener("pointerleave", hide);
    svg.addEventListener("blur", hide);
    svg.addEventListener("focus", () => show(points.length - 1));
    svg.addEventListener("keydown", e => {
      const d = e.key === "ArrowLeft" ? -1 : e.key === "ArrowRight" ? 1 : 0;
      if (!d) return;
      e.preventDefault();
      show(Math.min(points.length - 1, Math.max(0, at + d)));
    });
    return { plot, x, y, svg };
  }

  const stamp = day => Date.parse(day + "T00:00:00Z");

  /** Один ряд с заливкой, шкала от нуля, ширина по контейнеру: при смене размера вызвать снова. days: [{day, v}] */
  function areaChart(host, days, { name, label }) {
    const points = days.map(d => ({ t: stamp(d.day), v: d.v })).filter(p => p.t).sort((a, b) => a.t - b.t);
    const c = frame(host, {
      points, label, lo: 0, hi: Math.max(1, ...points.map(p => p.v)) * 1.08, height: 230, width: Math.max(280, host.clientWidth),
      rows: p => [[name, short(p.v), "var(--k-accent)"]]
    });
    if (!c) return;
    const line = points.map(p => `${c.x(p.t).toFixed(1)},${c.y(p.v).toFixed(1)}`).join(" L");
    const fade = svgEl("linearGradient", { id: host.id + "-fade", x1: 0, y1: 0, x2: 0, y2: 1 });
    fade.append(svgEl("stop", { offset: 0, "stop-color": "var(--k-accent)", "stop-opacity": 0.42 }), svgEl("stop", { offset: 1, "stop-color": "var(--k-accent)", "stop-opacity": 0.02 }));
    c.svg.prepend(fade);
    c.plot.append(
      svgEl("path", { d: `M${c.x(points[0].t)},${c.y(0)} L${line} L${c.x(points.at(-1).t)},${c.y(0)} Z`, fill: `url(#${host.id}-fade)` }),
      svgEl("path", { d: "M" + line, fill: "none", stroke: "var(--k-accent)", "stroke-width": 2, "stroke-linejoin": "round" }));
  }

  /** Две границы и полоса между ними. Дни без данных рвут линию. days: [{day, low, high}] */
  function bandChart(host, days, { title, lowName, highName, label }) {
    const points = days.map(d => ({ t: stamp(d.day), low: d.low, high: d.high }))
      .filter(p => p.t && p.low != null && p.high != null).sort((a, b) => a.t - b.t);
    const all = points.flatMap(p => [p.low, p.high]);
    const gap = (Math.max(...all) - Math.min(...all)) * 0.08 || 1;
    const c = frame(host, {
      title, label, points, lo: Math.max(0, Math.min(...all) - gap), hi: Math.max(...all) + gap, height: 190,
      legend: [[lowName, "var(--k-series-1)"], [highName, "var(--k-series-2)"]],
      rows: p => [[highName, num(p.high), "var(--k-series-2)"], [lowName, num(p.low), "var(--k-series-1)"]]
    });
    if (!c) return;
    const runs = [];
    for (const p of points) {
      const run = runs.at(-1);
      if (run && p.t - run.at(-1).t <= DAY) run.push(p);
      else runs.push([p]);
    }
    for (const run of runs) {
      const path = (key, list = run) => list.map(p => `${c.x(p.t).toFixed(1)},${c.y(p[key]).toFixed(1)}`).join(" L");
      if (run.length > 1)
        c.plot.append(svgEl("path", { d: `M${path("high")} L${path("low", [...run].reverse())} Z`, fill: "var(--k-accent)", "fill-opacity": 0.1 }));
      for (const [key, color] of [["low", "var(--k-series-1)"], ["high", "var(--k-series-2)"]])
        c.plot.append(run.length > 1
          ? svgEl("path", { d: "M" + path(key), fill: "none", stroke: color, "stroke-width": 2, "stroke-linejoin": "round" })
          : svgEl("circle", { cx: c.x(run[0].t), cy: c.y(run[0][key]), r: 4, fill: color }));
    }
  }

  /** Столбцы, шкала от нуля. days: [{day, v}] */
  function barChart(host, days, { title, name, label }) {
    const points = days.map(d => ({ t: stamp(d.day), v: d.v })).filter(p => p.t).sort((a, b) => a.t - b.t);
    const c = frame(host, {
      title, label, points, lo: 0, hi: Math.max(1, ...points.map(p => p.v)) * 1.05, height: 150,
      rows: p => [[name, num(p.v), "var(--k-accent)"]]
    });
    if (!c) return;
    const span = points.length > 1 ? c.x(points[0].t + DAY) - c.x(points[0].t) : 24;
    const w = Math.min(24, Math.max(2, span - 2));
    for (const p of points) {
      const top = c.y(p.v);
      const h = c.y(0) - top;
      if (h <= 0) continue;
      const r = Math.min(4, w / 2, h);
      const x = c.x(p.t) - w / 2;
      c.plot.append(svgEl("path", { fill: "var(--k-accent)", d: `M${x},${top + h} V${top + r} Q${x},${top} ${x + r},${top} H${x + w - r} Q${x + w},${top} ${x + w},${top + r} V${top + h} Z` }));
    }
  }

  return { init, cards, short, num, areaChart, bandChart, barChart };
})();
