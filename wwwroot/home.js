// Вкладка «Обзор»: сводка по остальным вкладкам. Свои данные — только /api/overview.
const Home = (() => {
  const $ = id => document.getElementById(id);
  const get = url => fetch(url).then(r => { if (!r.ok) throw new Error(url); return r.json(); });
  let days = 30;
  let overview = null;
  let status = null;
  const top = {};

  function cards() {
    const pf = top.portfolio;
    const sg = top.signal;
    const trip = top.trips?.[0];
    const wait = "считаем…";
    UI.cards("home-cards", [
      {
        label: "Портфель, прибыль в сутки", value: pf ? (pf.totals.positions ? UI.short(pf.totals.profit_day) : "—") : "…",
        sub: pf ? (pf.totals.positions ? `${pf.totals.positions} позиций, ${dec.format(pf.totals.roi_day_pct)}% от вложенного` : "под ваши параметры позиций нет") : wait
      },
      {
        label: "Крик", value: sg ? (sg.tone === "early" ? "рано" : iskWhole.format(sg.shown)) : "…",
        sub: sg ? (sg.tone === "early" ? `снимков за 48 ч: ${sg.recentSnapshots} из 2` : sg.shown ? "есть шанс заработать" : "сейчас тихо") : wait
      },
      {
        label: "Лучший рейс", value: top.trips ? (trip ? UI.short(trip.profit) : "—") : "…",
        sub: top.trips ? (trip ? `${hub(trip.from)} → ${hub(trip.to)}, прыжков ${trip.jumps}` : "выгодных корзин нет") : wait
      },
      {
        label: "Снимок рынка", value: UI.clock(status?.lastSnapshotAt), title: "Время московское",
        sub: status ? UI.age(status.lastSnapshotAt) + (status.nextSnapshotAt && status.state !== "orders" ? `, следующий ${UI.clock(status.nextSnapshotAt)}` : "") : ""
      }
    ]);
  }

  const hub = key => String(key).charAt(0).toUpperCase() + String(key).slice(1);

  /** rows: [{name, sub, value, note, typeId?}] */
  function list(id, rows, empty) {
    const box = $(id);
    box.replaceChildren();
    if (!rows.length) {
      const p = document.createElement("p");
      p.className = "list-empty";
      p.textContent = empty;
      box.append(p);
      return;
    }
    for (const r of rows.slice(0, 5)) {
      const row = document.createElement("button");
      row.type = "button";
      row.className = "list-row";
      for (const [cls, text] of [["list-name", r.name], ["list-value", r.value], ["list-sub", r.sub], ["list-note", r.note]]) {
        const span = document.createElement("span");
        span.className = cls;
        span.textContent = text;
        row.append(span);
      }
      row.addEventListener("click", r.open);
      box.append(row);
    }
  }

  function chart() {
    if (!overview) return;
    const from = overview.days.slice(-days);
    UI.areaChart($("home-chart"), from.map(d => ({ day: d.day, v: d.turnover, units: d.units })), {
      name: "оборот, ISK",
      label: "График: оборот рынка The Forge по дням. Стрелки влево и вправо — по дням."
    });
    const last = from.at(-1);
    const mean = from.reduce((a, d) => a + d.turnover, 0) / (from.length || 1);
    $("home-chart-note").textContent = last
      ? `В среднем ${UI.short(mean)} ISK в день. `
        + (overview.types < overview.typesTotal ? `По ${iskWhole.format(overview.types)} предметам из ${iskWhole.format(overview.typesTotal)}: у остальных нет свежей истории.` : `Предметов: ${iskWhole.format(overview.types)}.`)
      : "Истории пока нет: она докачивается после первого снимка.";
  }

  /** Снимок старше двух часов: всё на столе посчитано по старым ценам. */
  function stale(s) {
    const box = $("home-stale");
    const old = s.lastSnapshotAt && Date.now() - new Date(s.lastSnapshotAt) > 2 * 3600e3;
    box.hidden = !old;
    if (!old) return;
    box.textContent = s.state === "orders"
      ? `Снимку ${UI.age(s.lastSnapshotAt).replace(" назад", "")}. Уже снимаем новый, через пару минут цифры обновятся. `
      : `Снимку ${UI.age(s.lastSnapshotAt).replace(" назад", "")}: портфель, «Крик» и рейсы посчитаны по старым ценам. `;
    if (s.state === "orders") return;
    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "btn btn-secondary";
    btn.textContent = "Снять сейчас";
    btn.addEventListener("click", () => $("collect").click());
    box.append(btn);
  }

  let running = false;
  async function load() {
    if (running) return;
    running = true;
    const part = async (work, fail) => { try { await work(); } catch { fail?.(); } cards(); };
    const failed = id => () => list(id, [], "Не загрузилось. Повторим через 5 минут.");
    try {
      cards();
      await part(async () => { status = await get("/api/status"); });
      await part(async () => { overview = await get("/api/overview?days=90"); chart(); });
      await part(async () => {
        const q = new URLSearchParams({ marginFracMin: 3, marginFracMax: 100, dailyVolumeMin: 10, sort: "dailyIsk", dir: "desc" });
        const board = await get("/api/recommendations?" + q);
        list("home-board", board.rows.map(r => ({
          name: r.name, value: UI.short(r.dailyIsk), sub: `${UI.short(r.bestBuy)} → ${UI.short(r.bestSell)}`, note: `маржа ${pct.format(r.marginFrac)}`,
          open: () => openTypeProbe(r.typeId)
        })), "Подходящих вилок нет.");
      }, failed("home-board"));
      await part(async () => {
        top.signal = await get("/api/signals?kind=shout&sort=workedDays&dir=desc");
        list("home-signal", top.signal.rows.map(r => ({
          name: r.name, value: UI.short(r.dailyIsk), sub: `рабочих дней ${r.workedDays} из 7`, note: r.anomaly ? "подозрительно" : `маржа ${pct.format(r.marginFrac)}`,
          open: () => openTypeProbe(r.typeId)
        })), top.signal.banner || "Сейчас тихо.");
      }, failed("home-signal"));
      await part(async () => {
        top.portfolio = await get("/api/portfolio");
        list("home-portfolio", top.portfolio.rows.map(r => ({
          name: r.name, value: UI.short(r.profit_day), sub: `${iskWhole.format(r.qty)} шт на ${UI.short(r.capital)}`, note: `${dec.format(r.roi_day_pct)}% в сутки`,
          open: () => openTypeProbe(r.type_id)
        })), "Под ваши параметры позиций нет. После простоя вилкам нужно набрать часы.");
      }, failed("home-portfolio"));
      await part(async () => {
        const dto = await get("/api/haul/trips");
        top.trips = [...dto.trips].sort((a, b) => b.profit - a.profit);
        list("home-trips", top.trips.map(t => ({
          name: `${hub(t.from)} → ${hub(t.to)}`, value: UI.short(t.profit), sub: `груз ${UI.short(t.cost)}, прыжков ${t.jumps}`,
          note: t.gank_hits?.length ? t.gank_hits.join(", ") : `${dec.format(t.roi_pct)}%`,
          open: () => { applyHaulTab("trip", false); showView("haul"); }
        })), "Выгодных корзин под ваши лимиты нет.");
      }, failed("home-trips"));
    } finally { running = false; }
  }

  function init() {
    document.querySelectorAll("[data-days]").forEach(btn => btn.addEventListener("click", () => {
      days = Number(btn.dataset.days);
      document.querySelectorAll("[data-days]").forEach(b => b.classList.toggle("btn-secondary", b !== btn));
      chart();
    }));
    document.querySelectorAll("[data-go]").forEach(btn => btn.addEventListener("click", () => {
      if (btn.dataset.go === "haul") applyHaulTab("trip", false);
      showView(btn.dataset.go);
    }));
    let timer = 0;
    addEventListener("resize", () => { clearTimeout(timer); timer = setTimeout(() => { if (!$("view-home").hidden) chart(); }, 150); });
  }

  return { init, load, stale };
})();
