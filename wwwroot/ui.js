// Оформление: плитки, статус, переключатели фильтров/параметров, графики карточки.
// Данные и запросы — в index.html.
const UI = (() => {
  const nf = new Intl.NumberFormat("ru-RU", { maximumFractionDigits: 0 });
  const num = v => nf.format(Number(v) || 0).replace(/[\u00a0\u202f]/g, " ");

  /** 1 446 000 000 → «1,45 млрд». Только для плиток и осей, в таблицах — целые ISK. */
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

  function clock(iso) {
    if (!iso) return "ещё нет";
    const tz = { timeZone: "Europe/Moscow" };
    const d = new Date(iso);
    const time = d.toLocaleTimeString("ru-RU", { ...tz, hour: "2-digit", minute: "2-digit" });
    const day = d.toLocaleDateString("ru-RU", { ...tz, day: "2-digit", month: "2-digit" });
    return day === new Date().toLocaleDateString("ru-RU", { ...tz, day: "2-digit", month: "2-digit" }) ? time : `${day} ${time}`;
  }

  function age(iso) {
    if (!iso) return "";
    const min = Math.max(0, Math.round((Date.now() - new Date(iso)) / 60000));
    if (min < 60) return `${min} мин назад`;
    return min < 2880 ? `${Math.round(min / 60)} ч назад` : `${Math.round(min / 1440)} дн назад`;
  }

  function status(el, s) {
    const pill = (text, tone, extra) => {
      const p = node("span", "pill" + (extra ? " extra" : ""), text);
      if (tone) p.dataset.tone = tone;
      return p;
    };
    const busy = s.state && s.state !== "idle";
    const list = [pill(busy ? (s.detail || s.state) : "Готов", busy ? "busy" : "good")];
    list.push(pill(`Снимок ${clock(s.lastSnapshotAt)} МСК`, null, true));
    if (s.nextSnapshotAt && s.state !== "orders") list.push(pill(`Следующий ${clock(s.nextSnapshotAt)}`, null, true));
    if (s.lastError) list.push(pill(s.lastError, "bad"));
    el.replaceChildren(...list);
    el.title = busy ? "" : (s.detail || "");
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
      const key = "jita-filters-" + view.id;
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
      const key = "jita-params-" + panel.id;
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

  /** Покупка и продажа по дням; заливка между ними — вилка. Дни без снимков рвут линию. */
  function priceChart(host, quotes) {
    const points = (quotes || [])
      .map(q => ({ t: stamp(q.day), buy: q.best_buy > 0 ? Number(q.best_buy) : null, sell: Number(q.best_sell) || null }))
      .filter(p => p.t && p.buy && p.sell)
      .sort((a, b) => a.t - b.t);
    const all = points.flatMap(p => [p.buy, p.sell]);
    const min = Math.min(...all);
    const max = Math.max(...all);
    const gap = (max - min) * 0.08 || max * 0.05 || 1;
    const c = frame(host, {
      title: "Цены на Jita по дням", points, lo: Math.max(0, min - gap), hi: max + gap, height: 190,
      legend: [["Покупка", "var(--buy)"], ["Продажа", "var(--sell)"]],
      label: "График: лучшая покупка и лучшая продажа на Jita по дням. Стрелки влево и вправо — по дням.",
      rows: p => [["продажа", num(p.sell), "var(--sell)"], ["покупка", num(p.buy), "var(--buy)"]]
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
        c.plot.append(svgEl("path", { d: `M${path("sell")} L${path("buy", [...run].reverse())} Z`, fill: "var(--gold)", "fill-opacity": 0.1 }));
      for (const key of ["buy", "sell"]) {
        c.plot.append(run.length > 1
          ? svgEl("path", { d: "M" + path(key), fill: "none", stroke: `var(--${key})`, "stroke-width": 2, "stroke-linejoin": "round" })
          : svgEl("circle", { cx: c.x(run[0].t), cy: c.y(run[0][key]), r: 4, fill: `var(--${key})` }));
      }
    }
  }

  /** Один ряд с заливкой, шкала от нуля, ширина по контейнеру: при смене размера вызвать снова. days: [{day, v}] */
  function areaChart(host, days, { name, label }) {
    const points = days.map(d => ({ t: stamp(d.day), v: d.v })).filter(p => p.t).sort((a, b) => a.t - b.t);
    const c = frame(host, {
      points, label, lo: 0, hi: Math.max(1, ...points.map(p => p.v)) * 1.08, height: 230, width: Math.max(280, host.clientWidth),
      rows: p => [[name, short(p.v), "var(--gold)"]]
    });
    if (!c) return;
    const line = points.map(p => `${c.x(p.t).toFixed(1)},${c.y(p.v).toFixed(1)}`).join(" L");
    const fade = svgEl("linearGradient", { id: host.id + "-fade", x1: 0, y1: 0, x2: 0, y2: 1 });
    fade.append(svgEl("stop", { offset: 0, "stop-color": "var(--gold)", "stop-opacity": 0.42 }), svgEl("stop", { offset: 1, "stop-color": "var(--gold)", "stop-opacity": 0.02 }));
    c.svg.prepend(fade);
    c.plot.append(
      svgEl("path", { d: `M${c.x(points[0].t)},${c.y(0)} L${line} L${c.x(points.at(-1).t)},${c.y(0)} Z`, fill: `url(#${host.id}-fade)` }),
      svgEl("path", { d: "M" + line, fill: "none", stroke: "var(--gold)", "stroke-width": 2, "stroke-linejoin": "round" }));
  }

  function volumeChart(host, history, region) {
    const points = (history || [])
      .map(d => ({ t: stamp(d.day), v: Number(d.volume) || 0 }))
      .filter(p => p.t)
      .sort((a, b) => a.t - b.t);
    const c = frame(host, {
      title: `Продано штук за день, ${region || "регион"}`, points, lo: 0, hi: Math.max(1, ...points.map(p => p.v)) * 1.05, height: 130,
      label: "График: сколько штук продано в регионе по дням. Стрелки влево и вправо — по дням.",
      rows: p => [["штук", num(p.v), "var(--gold)"]]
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
      c.plot.append(svgEl("path", { fill: "var(--gold)", d: `M${x},${top + h} V${top + r} Q${x},${top} ${x + r},${top} H${x + w - r} Q${x + w},${top} ${x + w},${top + r} V${top + h} Z` }));
    }
  }

  return { init, cards, short, num, clock, age, status, priceChart, volumeChart, areaChart };
})();
