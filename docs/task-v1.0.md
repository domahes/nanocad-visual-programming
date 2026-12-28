# Задача: этап 1.0 — Поставка (релизная сборка, миграции, регрессия и матрица совместимости)

**Базовый коммит:** `5d8e159` (`v0.9` уже зафиксирован и отправлен в `origin/main`)  
**Зависимости:** обязательные сценарии `v0.2.1` – `v0.9` (`165/165` автотестов в 10 наборах + живые приёмки в nanoCAD 26)  
**Приоритет по [ROADMAP.md](../ROADMAP.md):** `P1 · Поставка`

---

## 1. Контекст и цель этапа

К версии `v0.9` реализован весь функциональный и инфраструктурный объём платформы:
- **Ядро (`Graph.Core`):** 56 встроенных 2D/3D/BIM/AI/MCP-узлов, до **1024** узлов и **1 МиБ** JSON (`4 МиБ` `.nvp`), итеративный обход без риска `StackOverflowException`, подграфы `.nvpsub.json`, динамические модули C# (`.dll`) через `AssemblyLoadContext`.
- **Редактор (`Graph.Editor.Wpf` · `0.9`) и фасад (`Graph.Editing`):** живой холст, `XY | XZ | Изо` проекция, Watch, AI-ассистент с предпросмотром diff и единым `Ctrl+Z`, специализированные 3D/BIM-агенты, ручной запуск и фиксация AI/MCP-узлов без утечки секретов, общая сессия WPF ↔ MCP.
- **MCP (`Graph.Mcp.Server`):** 10+ инструментов, ресурсы, промпты, прогресс и отмена; два транспорта — `stdio` и **Streamable HTTP** (`--http`, SSE, `Mcp-Session-Id`, Bearer-токен, `Origin`-проверка, лимиты `413`/`429`, 16 параллельных запросов) с сохранением разделения прав L0–L4.
- **nanoCAD 26 (`Graph.NanoCad`):** чтение в `StartOpenCloseTransaction()` по Named Pipes, `TransientManager` без изменения `DBMOD`/Undo, параметрическая синхронизация 2D/3D/BIM по `Handle` (`NVPSYNC`, `NVPAPPLY`), `Xrecord` `NVP_BIM_V1`, `NVPDIAG3D`, единый `1× Ctrl+Z` и `NVPTESTROLLBACK`.

Цель этапа **1.0 · Поставка** — перевести накопленный код из серии сборок разработчика в **воспроизводимый, документированный и проверенный релиз `1.0.0`**:

1. Сделать **единый воспроизводимый релизный конвейер** (сборка, прогон всех наборов тестов, упаковка переносимого комплекта + SHA-256 контрольные суммы).
2. Добавить **инструмент и проверки миграции/совместимости** прежних графов `.json` и проектов `.nvp` версий `v0.1`–`v0.9`.
3. Выполнить **перекрёстную проверку совместимости MCP** минимум с **двумя независимыми клиентами и двумя серверами** (как явно требуется в `ROADMAP.md` перед 1.0) и зафиксировать реальную матрицу поддерживаемых версий nanoCAD и MCP.
4. Довести мелкие шероховатости (быстрое хеширование in-process кэша `GraphEvaluationCache` по выводу [v0.9-perf-report.md](v0.9-perf-report.md), финальные номера версий `1.0.0`, единый раннер регрессии и итоговая живая приёмка в nanoCAD 26).

---

## 2. Границы и обязательные инварианты

- **Без поломки обратной совместимости:** все графы из [examples/](../examples) (включая v0.1 `truss.json`, v0.4 `parametric-truss.json`/`column-grid.json`/`radial-array.json`/`mixed-geometry.json`, v0.8 `3d/frame-2floor.json`/`truss-3d.json`, подграфы `.nvpsub.json` и старые `.nvp` проекты без новых полей) обязаны открываться и выполняться в `1.0` с тем же результатом.
- **Честная воспроизводимость в текущей среде:** если в окружении нет полного `.NET SDK` (`dotnet --info` показывает `No SDKs were found`), основной воспроизводимый сценарий сборки опирается на `tools/build-local.ps1` (Roslyn + .NET 6 Runtime), а `.csproj`/SLN-проекты поддерживаются актуальными для штатной сборки под MSBuild с пометкой о фактическом статусе проверки в документации.
- **Безопасность L0–L4 и секретов:** никакой встроенной телеметрии/ключей в дистрибутиве; `McpHttpHost` по-прежнему разрешает только loopback без `--allow-remote` и требует Bearer-токен из окружения.
- **Изоляция процессов:** живые прогоны в nanoCAD 26 выполняются строго в отдельном чистом процессе `nCad.exe` (предуществующие окна пользователя не затрагиваются).

---

## 3. Декомпозиция работ

### Пакет 10.1 · Быстрый in-process кэш, версии `1.0.0` и аудит миграций

- **Оптимизация `GraphEvaluationCache` ([GraphEngine.cs](../src/Graph.Core/GraphEngine.cs)):**
  - По рекомендации из [v0.9-perf-report.md](v0.9-perf-report.md) заменить SHA-256 при вычислении ключа in-process кэша на быстрый детерминированный хеш `byte[]` / `ulong` (например, FNV-1a / xxHash-стиль без строковых промежуточных аллокаций на каждый узел), оставив криптографический SHA-256 для DWG-отпечатков (`CadGeometryFingerprint`) и `ManualNodeSettings`.
  - Повторно снять замеры `Graph.Reliability.Tests` на `100 / 500 / 1000` узлах и убедиться, что `warmMs` на 500 и 1000 узлах заметно **быстрее** `coldMs`.
- **Миграция и нормализация прежних графов и проектов:**
  - Добавить `GraphMigrator` в `Graph.Editing` (и подкоманду `Graph.Cli migrate <file.json|.nvp> [--check] [--out <path>]`):
    - нормализация устаревших `.nvp` файлов (добавление отсутствующих полей `BoolValue`, `StringValue`, `Manual` по умолчанию без потери координат);
    - диагностика устаревших лимитов, неактуальных портов или неканонических полей JSON v1;
    - идемпотентность: повторный прогон `migrate` не изменяет уже актуальный файл.
- **Версионирование `1.0.0`:**
  - Обновить видимые версии до `1.0.0`: заголовок `Graph Editor  ·  1.0` ([Program.cs](../src/Graph.Editor.Wpf/Program.cs)), `serverInfo.version = "1.0.0"` в `Graph.Mcp.Server`, версию протокола/информацию хоста без нарушения совместимости и добавить сборный `Version`/`AssemblyInformationalVersion` = `1.0.0` в `tools/build-local.ps1` и `.csproj` (или `Directory.Build.props`).

### Пакет 10.2 · Совместимость MCP (`>= 2` клиентов × `>= 2` серверов)

Согласно требованиям [ROADMAP.md](../ROADMAP.md) перед `1.0`:
- Записать **независимые перекрёстные тесты совместимости** в новом наборе `tests/Graph.Release.Tests`:
  1. **Два независимых MCP-клиента к `Graph.Mcp.Server`:**
     - Клиент №1: встроенный `McpStdioClient` + внешний независимый скрипт-клиент (например, PowerShell / Python JSON-RPC 2.0 по `stdio`, не разделяющий код с `Graph.Mcp.Server`) — `initialize`, согласование версий протокола (`2024-11-05` и `2026-07-28`), `tools/list`, `tools/call`, `resources/read`, `prompts/get`, неверные аргументы, отмена, путь traversal (`403` / `-32001`).
     - Клиент №2: независимый Streamable HTTP клиент (`HttpClient` с `Accept: text/event-stream` и без него, `Mcp-Session-Id`, `Bearer`, `DELETE`).
  2. **Два независимых MCP-сервера для `McpStdioClient`:**
     - Сервер №1: наш `Graph.Mcp.Server.dll` (`node_search`, `graph_evaluate`).
     - Сервер №2: независимый тестовый MCP-сервер (минимальный внешний процесс на Python / PowerShell по `stdio`, эмулирующий сторонние инструменты, задержки, неверную схему ответа и `protocolVersion`), проверяющий `McpStdioClient` + `ManualNodeRunner`.
- Зафиксировать результаты проверок совместимости (поддержанные версии MCP `2024-11-05`..`2026-07-28`, транспорты `stdio` и `Streamable HTTP`, несовместимые кейсы, обработка ошибок и отмены) в `docs/compatibility-matrix.md`.

### Пакет 10.3 · Воспроизводимая релизная сборка и упаковка (`tools/package-release.ps1`)

- Обновить `tools/build-local.ps1` и создать `tools/package-release.ps1`:
  - чистая сборка релиза в `artifacts/release/nvp-1.0.0-win-x64/` (все исполняемые модули: `Graph.Core.dll`, `Graph.Editing.dll`, `Graph.CadBridge.dll`, `Graph.Cli.dll` + `.runtimeconfig.json`, `Graph.Mcp.Server.dll` + `.runtimeconfig.json`, `Graph.Editor.Wpf.dll` + `.runtimeconfig.json`, `Graph.NanoCad.dll`, `extensions/SampleNodeLibrary.dll`, `Start-Editor.cmd`, `Start-McpHttp.cmd` или инструкция запуска, примеры `examples/`, документация `README.md` / `docs/compatibility-matrix.md`);
  - автоматический прогон **всех** автономных тестовых наборов (11 наборов, включая `Graph.Release.Tests`) как обязательный шлюз перед упаковкой;
  - генерация `SHA256SUMS.txt` и `release-manifest.json` (версия `1.0.0`, базовый коммит, список артефактов, дата сборки UTC, версии Runtime и nanoCAD SDK) + опциональная упаковка в `.zip` (`artifacts/release/nvp-1.0.0-win-x64.zip`).
- Добавить воспроизводимый раннер `tools/run-all-tests.ps1` (запуск из одной команды с единой сводкой по всем 11 наборам).

### Пакет 10.4 · Регрессия, живая приёмка v1.0 в nanoCAD 26 и итоговая документация

- Создать `tests/Graph.Release.Tests` (`Graph.Release.Tests.csproj` + `Program.cs`):
  - регрессия всех примеров v0.1–v0.8 (`truss`, `parametric-truss`, `column-grid`, `radial-array`, `mixed-geometry`, `3d/frame-2floor`, `3d/truss-3d`) по CLI / WPF / MCP / `CadPlan`;
  - тесты `GraphMigrator` и `Graph.Cli migrate` для старых форматов `.nvp` (v0.2–v0.8) и `.json`;
  - тесты перекрёстной совместимости MCP (`>= 2` клиентов × `>= 2` серверов);
  - проверка релизного пакета (`artifacts/release/nvp-1.0.0-win-x64`): наличие всех файлов, валидность `SHA256SUMS.txt`, успешный запуск упакованных `Graph.Cli.dll` и `Graph.Mcp.Server.dll` прямо из папки релиза.
- Провести **финальную живую сквозную приёмку `1.0`** в отдельном процессе nanoCAD 26 (из собранного релизного комплекта `artifacts/release/nvp-1.0.0-win-x64/Graph.NanoCad.dll`):
  1. Проверка `NVPBRIDGE` + `NVPDIAG3D` → `1× Ctrl+Z` (`0` объектов).
  2. 2D сценарий: `NVPSYNC` (`examples/truss.json` `60×35`) → `NVPSYNC` (`80×50`, те же `Handle`) → `1× Ctrl+Z` → `60×35`.
  3. 3D + BIM + CLI + MCP HTTP сценарий: запуск `Graph.Mcp.Server.dll --http` + `--cad-pipe`, `cad_plan_changes`, `cad_request_apply` на `examples/3d/frame-2floor.json` → `NVPAPPLY` человеком в nanoCAD → `cad-inspect --model` → `NVPTESTROLLBACK` → `NVPPREVIEW` / `NVPCLEAR`.
- Обновить итоговую документацию:
  - [compatibility-matrix.md](compatibility-matrix.md) — матрица поддерживаемых версий nanoCAD 26, .NET 6 Desktop Runtime, MCP (`stdio` / Streamable HTTP, `2024-11-05`–`2026-07-28`), форматов файлов и известных ограничений;
  - [README.md](../README.md) — финальное руководство пользователя, администратора MCP HTTP и инструкция по релизной установке;
  - [ROADMAP.md](../ROADMAP.md) — статус **`1.0 · Поставка [x]`**, итоги достижения стратегической цели и честная фиксация непокрытых конфигураций (например, MSBuild с `.NET SDK`, коммерческий nanoCAD BIM/IFC);
  - [architecture.md](architecture.md) — финальный архитектурный обзор релиза `1.0.0`.

---

## 4. Критерии приёмки (Definition of Done)

- [ ] Запущен единый скрипт сборки и упаковки релиза `tools/package-release.ps1` → создан комплект `artifacts/release/nvp-1.0.0-win-x64/` (+ `.zip` и `SHA256SUMS.txt`).
- [ ] Инструмент миграции (`Graph.Cli migrate`) переводит/нормализует прежние `.nvp` и `.json` без потерь и работает идемпотентно.
- [ ] `GraphEvaluationCache` ускоряет повторный расчёт 500 и 1000 узлов относительно холодного прогона (обновлены замеры в `docs/v0.9-perf-report.md` или `docs/release-v1.0.md`).
- [ ] Пройдена перекрёстная проверка MCP с минимум 2 независимыми клиентами и 2 серверами; результаты занесены в `docs/compatibility-matrix.md`.
- [ ] Все **11/11** наборов автотестов (включая `Graph.Release.Tests`) проходят 100% (`PASS`) на релизной сборке.
- [ ] Пройдена финальная живая приёмка релизной `Graph.NanoCad.dll` в отдельном процессе nanoCAD 26 (2D + 3D/BIM + `NVPAPPLY` от MCP + `1× Ctrl+Z` + `NVPTESTROLLBACK`), без вмешательства в предуществующие процессы пользователя.
- [ ] `README.md`, `ROADMAP.md`, `docs/architecture.md` и `docs/compatibility-matrix.md` обновлены под релиз `1.0.0`.

---

## 5. Вне области этапа 1.0 (возможный backlog после релиза)

- Сборка установщика `.msi` / WiX и цифровая подпись Authenticode.
- Выделение вычислительных модулей на Rust (остаётся в резерве по инварианту — на 1000 узлах C# выполняется за миллисекунды).
- Нативный импорт `.ifc` / вертикальные API `Multicad.Architecture` при тестировании на коммерческой конфигурации nanoCAD BIM.
