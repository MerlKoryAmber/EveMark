# SKELETON — EveMark

Актуальная карта. Читать перед задачей. Обновлять в том же шаге, если меняются структура, схема БД, пороги доски или сигналов.

Имя на экране и в трее: MK Jitawatch. Файл exe остаётся `JitaWatch.exe`. Каталог: `C:\Code\jita-watch`. Репозиторий: https://github.com/MerlKoryAmber/EveMark. Для человека: `README.md` (кратко) и `docs/OPISANIE.md` (подробно зачем и что умеет). Знак в шапке — `wwwroot/assets/brand-mark.png`. Вкладка и трей — готовый `wwwroot/favicon.ico` из squid-panel, он же `app.ico`.

## Статус
Локальный стол работает (после 0.2.2: слежение 5 мин, медиана 7д, доля захвата, станционные fills). Ордера только читаются. Приёмку ставит человек.

История ESI: 404 и 400 с текстом `not tradable` — пустая история, на The Forge тип уходит в `no_trade`. Другой 400 — ошибка, данные не трогаем. 420 — ждём `X-Esi-Error-Limit-Reset`, до 6 попыток.

## Корень
| Путь | Роль |
|------|------|
| `Program.cs` | Kestrel `http://127.0.0.1:8741`, корень контента = каталог exe |
| `CollectorService.cs` | Часовой снимок, имена, история, отсев украшений |
| `WatchPollService.cs` | Watchlist каждые `WatchPollMinutes` (5), ETag, fills / price_mover |
| `EsiClient.cs` | ESI: регионы, type orders+ETag, история, имена |
| `MarketDb.cs` / `MarketDb.Watch.cs` | SQLite, доска, сигналы, watchlist |
| `FeeMath.cs` | Налог, брокер, маржа |
| `FileLog.cs` | Лог в `data/jita.log`, обрезка на 2 МБ, хвост 512 КБ |
| `TrayContext.cs` | Трей: Открыть / Сигнал / «Оповещения о заработке» / Выход. Шарик «Крик» отключается галкой (`setting.tray_notify`) |
| `MarketOptions.cs` | Регион, станция, порог цены, период снимка |
| `appsettings.json` | Значения `Market` |
| `wwwroot/index.html` | Разметка и вся логика экранов: запросы, таблицы, формы |
| `wwwroot/app.css` | Все стили: цвета в `:root` (тёмно-синий и золото), иконки `data-icon` |
| `wwwroot/ui.js` | Оформление: плитки, статус, кнопки «Фильтры» и «Параметры», графики карточки (`UI.priceChart`, `UI.volumeChart`) |
| `app.ico` | Иконка exe. Трей читает `wwwroot/favicon.ico`, тот же файл |
| `CLAUDE.md` | Метод агента. Читать до этой карты |
| `wwwroot/home.js` | Вкладка «Обзор»: сводка из готовых запросов и `/api/overview` |
| `MarketDb.BookLevels.cs` | Стакан вглубь: запись при снимке, чтение для рейса |
| `MarketDb.Overview.cs` | Оборот The Forge по дням, кэш 15 минут |
| `docs/ui-kit/` | Инструкция и образец интерфейса для соседних проектов. Копия, сама не обновляется |
| `docs/SKELETON.md` | Эта карта |
| `CURSOR_HANDOFF.txt` | Короткий статус сессии |
| `.claude/settings.json`, `.claude/hooks/graphify-gate.ps1` | Хук Claude Code: широкий поиск по коду — только через граф |
| `.cursor/rules/claude-method.mdc` | Выжимка `CLAUDE.md` для Cursor (проверяющий) |
| `tools/graphify.ps1`, `tools/graphify-setup.ps1`, `.graphifyignore` | Обёртка графа для Cursor и исключения. Остальное в `tools/` не в git |

## Не в git
`bin/`, `obj/`, `publish/`, `data/`, `graphify-out/` (граф, `graphify update .` после правок кода; исключён и из сборки), базы. Живая база и лог: `publish\data\jita.db`, `publish\data\jita.log`. Каталог `data\` у исходников — не живой.

## Запуск
Публикация самодостаточная, Windows x64, .NET на той машине не нужен: `dotnet publish JitaWatch.csproj -c Release -r win-x64 --self-contained true -o publish`. Перед этим остановить `JitaWatch.exe` (файл занят). Старт с рабочим каталогом `publish`. `publish\data` не удалять. Копировать на другой компьютер всю папку `publish`. Если `data\jita.db` рядом с exe нет, старт спрашивает, создать ли новую. Отказ — выход, файл не создаётся.

## Рынок
- Снимок раз в час по регионам хабов: The Forge, Domain, Sinq Laison, Heimatar, Metropolis.
- **Закуп** — книга из `location_quote` по галкам Jita / Perimeter (по умолчанию обе). Сигнал по-прежнему смотрит полную склейку снимка. Структуры игроков ESI без логина не отдаёт — хвост.
- **Развоз** — отдельный раздел. В `location_quote` sell от 500 тыс. ISK. Только выгодные мгновенные связки A→B (в скупку, без брокерской). Колонки «Выставить» / «Маржа выст.» — лучший sell на месте назначения и маржа с брокерской и налогом. «Объём/сутки» — вчерашняя история ESI региона назначения (не Forge всегда). Хабы: Jita, Perimeter, Amarr, Dodixie, Rens, Hek. Прыжки из ESI route, м³/шт из universe/types. `daily_history` / `history_sync` ключ `(region_id, type_id)`.
- В базе по типу на доске: лучшая покупка = max buy, лучшая продажа = min sell.
- Объём и число ордеров — внутри 1% от лучшей цены. Покупка: цена ≥ bestBuy×0.99. Продажа: цена ≤ bestSell×1.01.
- Пороги sell при съёме из `setting`: `min_sell_price` (закуп, по умолчанию 1e6), `min_haul_sell_price` (развоз, по умолчанию 5e5). Настраиваются в UI.
- Доска Закуп: `board_positive_margin` (по умолчанию вкл.) — скрывать маржу ≤ 0 после комиссий. Только отображение закупа; съём / сигнал / портфель / развоз не трогает.
- Объём/сутки на закупе = **медиана** ESI The Forge за до 7 полных дней; оценка = маржа × min(медиана×доля_захвата, полосы 1%). Доля = 1/число уникальных order_id из `price_mover` за ~6 ч (иначе max ордеров в полосе). Станционный объём 24ч — `watch_fill`. Watchlist: таблицы `watchlist`, `watch_order`, `watch_fill`, `price_mover`, `esi_etag`. API: `GET|POST|DELETE /api/watch`, `POST /api/watch/batch`, `POST /api/watch/poll`. На закупе и в портфеле — чекбоксы строк + кнопка «В слежение» (пакет на Jita 4-4); ручной typeId на вкладке Слежение остаётся.
- Имена: sync тянет ESI `/universe/names` для типов закупа и развоза без имени или с заглушкой `#id`. Пока имени нет — в таблице `#typeId`, не голый номер.
- Часы на **закупе** — непрерывная серия живой вилки по `taken_at` (floor часов): маржа > 0, обе стороны ≥ 2 шт.; разрыв > **3 ч** (`SignalRule.MaxHoursGap`) рвёт. Не число волн. Типа нет в последнем снимке доски — 0 часов.
- Часы в **сигнале** — скользящее окно **48 ч** (`SignalRule.Lookback`): мёртвая вилка рвёт, простой без снимков (ПК выключен) — нет; потолок 48. Ранний баннер считает снимки за те же 48 ч. Средняя в сигнале — VWAP ESI Forge за до **2** полных дней (`SignalRule.AverageDays`). Дёргают/сжатие по-прежнему шаг ≤ 90 мин.
- Доска не показывает маржу выше 5 000% от покупки (жёстко). Плюсовая маржа — галка в Настройках (`board_positive_margin`). Кнопка «Столбцы» на закупе и в сигнале прячет столбец вместе с фильтром. Выбор хранится в браузере.
- Таблица не шире окна. Предмет стоит на месте, остальные столбцы едут по нижней полосе.
- Деньги в UI целыми ISK. Объёмы, часы и проценты — как есть. В полях от/до у денег и объёмов те же группы разрядов, что в столбце. Процент в фильтре как на экране: 5 = 5%. Фильтр от/до, пустая граница не режет. Страница 200.
- Перестановок: сколько раз можно опустить продажу, пока кончится маржа с единицы. Формула EVE при Advanced Broker Relations 0: 50% × брокерская × цена продажи. Рост цены и минимум 100 ISK за приказ в это число не входят.
- Сдвигов в сутки (MovesPerDay): смены лучшей цены за последние 48 наблюдавшихся часов, пары снимков с разрывом > 90 мин не считаются; пар нет — берётся `pf_max_relists_day`. Плата за перестановку — с остатка ордера; для партии q за сутки: 50% × брокерская × (buy × перест. buy + sell × перест. sell) × q/2 (остаток тает, в среднем половина). Перестановок не больше `pf_max_relists_day` (12).
- «Нетто» (Дёргают): маржа со штуки минус перестановки за сутки в buy и сутки в sell, тот же предел.
- На лучшей покупке и на лучшей продаже — штуки ровно по лучшей цене. Полоса 1% остаётся в «На покупке» и «На продаже». В старом снимке, где этого ещё не считали, стоит прочерк.
- Капитал = покупка × меньшая из двух полос 1%. Дней = этот объём / вчерашний объём The Forge. В день = оценка за сутки / капитал.

## Комиссии
Налог 7.5%×(1−0.11×Accounting). Брокер 3%−0.3%×BrokerRelations−0.03%×фракция−0.02%×корп, пол 1%. По умолчанию Accounting V, Broker Relations V, стендинги 0. Хранятся в `setting`. Маржа = sell×(1−брокер−налог) − buy×(1+брокер). Перестановка в маржу не входит.

## Сигналы
Общий вход: маржа после комиссий 3–100%, объём/сутки (медиана) ≥ 10.

| Раздел | Условие |
|--------|---------|
| Крик | ≥ 6 снимков за 48 ч, часы ≥ 6 в окне 48 ч, оценка ≥ 10 млн, средняя 1–2 дня ESI внутри спреда. Тонко: «покупка», если buy×2 < sell; «продажа», если sell×2 < buy |
| Мимо цены | Те же ворота, средняя вне спреда |
| Дёргают | ≥ 4 снимка. Лучшая покупка или продажа менялась каждый шаг, серия ≥ 3, смотрим до 5 шагов, разрыв ≤ 90 минут |
| Сжимается | Маржа > 0 и строго падает 3 часа подряд. «Маржа была» — маржа в начале падения |

Шарик трея только когда есть Крик. У заголовков столбцов в сигнале подсказка при наведении, простым языком. Ссылка на предмет: `https://evetycoon.com/market/{typeId}`, карточка EveTycoon.

## Что не грузится
`reject.reason`: `cosmetic`, `special_edition`, `blueprint` (галочки в Настройках, по умолчанию все вкл.), `no_trade` (история без сделок). Старые скины могут лежать как `skin`. `Unreject` снимает только `no_trade`. Тип без сделок, попавший под отсев по имени, хранится как `cosmetic|no_trade` и т.п.: снимут галку — вернётся `no_trade`. Сохранение настроек пересобирает name-фильтры.

- `IsCosmetic`: ` SKIN`; Men's/Women's; Apparel; Camo…; слова Jacket, Boots, Suit…
- `IsSpecialEdition` (категория ESI 63): `Special Edition`; `Tournament Card`; префикс `NEO YC`; датированный `YC1xx.` (не строка «Special Edition Assets» в имени — её у типов нет)
- `IsBlueprint`: имя содержит `Blueprint`

## База
SQLite WAL. Деньги в TEXT. Таблицы: `snapshot`, `quote`, `type_name`, `daily_history`, `history_sync`, `setting`, `reject`, `status`, `location_*`, `watchlist`, `watch_order`, `watch_fill`, `price_mover`, `esi_etag`, `book_level`. Срок хранения 1–400 дней, по умолчанию 120 (`setting.keep_days`). Чистка после снимка без VACUUM. Сохранение настроек чистит и делает VACUUM.

## API
`GET /api/status`, `GET|POST /api/settings`, `POST /api/collect`, `GET /api/recommendations`, `GET /api/signals`, `GET /api/haul`, `GET /api/haul/trips`, `GET /api/haul/trip`, `GET|POST /api/haul/settings`, `POST /api/haul/pack` (старый рюкзак), `GET /api/portfolio`, `GET /api/portfolio/excluded` (id и имена), `GET /api/type/{id}/probe` (карточка: вердикт; `quotes` покупка/продажа Jita по дням; `history` ESI; `station_days` buy/sell при слежении), `GET /api/contracts`, `GET|POST /api/notes`, `GET /api/backtest/shout`, `POST /api/refine`, `GET /api/refine/ores`, `GET|POST|DELETE /api/watch`, `POST /api/watch/batch`, `POST /api/watch/poll`.
Файлы: `Portfolio.cs`, `HaulTrip.cs`, `HaulPro.cs`, `Anomaly.cs`, `Refine.cs`, `MarketDb.Extra.cs`, `MarketDb.HaulTrip.cs`.
Портфель (ТЗ): кандидаты с доски закупа; оптимизатор лагранж+trim; `pf_*` (в т.ч. `pf_min_volume_day`=10 — медиана объёма/сутки; `pf_max_competitors`=0 — без лимита, иначе отсев; `pf_max_relists_day`=12). Вилка как в «Крике» (`SignalRule.RealSpread`): маржа 3–100%, средняя за 1–2 дня внутри спреда, нет средней — отсев. Конкуренты — то же число, что на закупе (`price_mover` за 6 ч, иначе полоса 1%), доля = 1/(конкуренты+1), не выше `pf_max_market_share`. Конкуренты и станционный объём — только по хабам выбранного источника. `--test-portfolio`, правки аудита — `--test-audit` (`AuditSelfTest.cs`).
Развоз «Рейс» (ТЗ `HAULING_SPEC`): подвкладка рядом с доской; `hl_*`; лоты instant/list/best по уровням `book_level` (до 10 на сторону, `Book.MaxLevels`; только последний снимок, чей он — `setting.book_level_snapshot`; предметы хотя бы на двух хабах). Уровней этого снимка нет — глубина = touch. `min_volume` скупщика: партия набирается с нескольких уровней продажи, обрезанная трюмом ниже минимума не берётся (`OptimizeWholeBids`). `depth=1..10` в `/api/haul/trips` и `/trip` — для сверки. Рынок рейса в памяти 10 минут (`LoadTripMarketAsync`); `best_sell_issued`/`best_buy_issued`. List: sell_post = min(ask−tick, max avg истории `hl_list_hist_days`=14, мин. best_sell хабов кроме A и B); ask старше `hl_list_max_ask_age_days`=7 — ask не якорь, остаётся min(история, те же соседи); V_B≥10, ≥3 sell, вилка≤2×, sell≤2×ask; `days_to_sell`≤горизонт; skip reject; жадный §5.2; `--test-haul`. UI: «Возраст ask», поля возраста/истории в «прочее»; меню столбцов доски не трогает рейс.
Обзор — вкладка по умолчанию. `GET /api/overview?days=7..90`: штук × средняя цена по предметам, история которых сверена сегодня или вчера; последний день отрезается, если предметов в нём меньше 85% от медианы предыдущих (`TrimPartialTail`). Навигация: Обзор · Закуп · Сигнал · Портфель · Развоз · Слежение · Ещё · Настройки. Последняя вкладка (и подвкладка Рейс) — в `localStorage` / hash, F5 не сбрасывает в Закуп.
