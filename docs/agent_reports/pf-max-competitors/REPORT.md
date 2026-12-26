# Портфель: макс. конкурентов

## Что сделано
- `PortfolioSettings.MaxCompetitors` / `setting.pf_max_competitors` (по умолчанию `0` = без лимита).
- Отсев кандидатов, если `Competitors > MaxCompetitors` (то же число, что в столбце: max ордеров buy/sell в полосе 1%).
- UI поле «Макс. конкурентов», счётчик `high_competitors` в «Отсеяно».
- SKELETON / OPISANIE / handoff обновлены.

## Проверка
- `GET /api/portfolio` отдаёт `maxCompetitors`.
- При `maxCompetitors=3` растёт `rejected_count.high_competitors`, позиций меньше.

## Статус
РЕАЛИЗОВАНО НО НЕ ПРИНЯТО.
