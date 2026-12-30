# Дорожная карта развития: v1.1 → v2.0 (Live-режим и уровень Dynamo)

Документ продолжает основную [дорожную карту](../ROADMAP.md) после релиза **`1.0.0`** (коммит `494c843`). Цель цикла — добавить полноценный реактивный **live-режим** с чертежом nanoCAD 26 (`v1.1`–`v1.3`) и приблизить возможности платформы к **Dynamo for Revit** (`v1.4`–`v2.0`), сохраняя независимость ядра, открытый JSON-формат и барьер безопасности **L0–L4** для AI/MCP-агентов.

---

## 1. Отправная точка (`1.0.0`) и неизменяемые инварианты

### Что уже готово в `1.0.0`
- **Ядро `Graph.Core`:** `56` встроенных узлов (2D, 3D, BIM), лимиты `1024` узла / `1 МиБ` JSON / `4 МиБ` NVP, итеративное вычисление без риска переполнения стека, потокобезопасный кэш.
- **Прикладной слой `Graph.Editing`:** пакетные команды, предложения (`diff` + `BaseRevision`), подграфы `.nvpsub.json`, загрузчик внешних модулей `IGraphNodeModule`, миграция `Graph.Cli migrate`.
- **Интеграция `Graph.CadBridge` + `Graph.NanoCad`:** канал `nvp-cad-bridge-v1`, чтение выборки/слоёв/модели через `StartOpenCloseTransaction`, временное отображение `TransientManager` (`NVPPREVIEW`/`NVPCLEAR`), параметрические привязки `Handle` + `Xrecord` (`NVPSYNC`/`NVPAPPLY`/`NVPTESTROLLBACK`).
- **MCP-сервер `Graph.Mcp.Server`:** `stdio` и Streamable HTTP (Bearer, Origin, SSE, `413`/`429`), полный маппинг 2D/3D/BIM в `cad_plan_changes` и `cad_request_apply`.
- **Подтверждённая база:** **175/175** автономных проверок в **11/11** наборах и живая приёмка **`R01`–`R04` (4/4 PASS)** в nanoCAD `26.0.7714.4962`.

### Инварианты для `v1.1`–`v2.0`
1. **Независимость `Graph.Core`:** вычислительное ядро не зависит от WPF, nanoCAD, сети и моделей ИИ; одинаковый граф даёт идентичный результат в CLI, WPF, плагине и MCP.
2. **Строгое сохранение L0–L4:** автоматическая запись в DWG (`Live Sync`) разрешена **только** для локальных действий человека (`ChangeOrigin.HumanLocal`) при явно включённом режиме на пару `(documentId, graphKey)`. Внешние AI/MCP-агенты **всегда** остаются за барьером `cad_plan_changes` → `cad_request_apply` → `NVPAPPLY`.
3. **Чистота предпросмотра:** `TransientManager` в режиме `Live Preview` никогда не изменяет `modelEntityCount`, `DBMOD` и стек `Undo`.
4. **Обратная совместимость форматов:** все новые поля JSON графа v1 и NVP v1 (например, `lacing`, `inputLevels`, параметры контролов) — опциональные, с поддержкой нормализации в `Graph.Cli migrate`. Старые примеры `1.0.0` продолжают вычисляться без изменений.

---

## 2. Сводная таблица этапов

| Этап | Фаза | Приоритет | Зависимости | Ключевой результат | Измеримый критерий приёмки |
| --- | --- | :---: | --- | --- | --- |
| **`v1.1`** | A · Live-режим | P0 | `1.0.0` | **Выполнено:** Live Preview (WPF ↔ `TransientManager` с дебаунсом) | **186/186** тестов (`11/11`) + живой прогон в nanoCAD 26 (`2D median 16,25 мс`, `3D median 13,24 мс`, WPF бейдж `17,2 мс`, `modelCount=0`, `DBMOD=1→1`, `DocumentMismatch` заблокирован) |
| **`v1.2`** | A · Live-режим | P0 | `v1.1` | **Выполнено:** двусторонние события DWG (`cad/events`) и 7 CAD/BIM-узлов (`63` узла всего) | **190/190** тестов (`11/11`) + живой прогон в nanoCAD 26 (`entity_modified [536]`, `command_ended Move`, `document_activated`, `dyFromCache=True`, `entsFromCache=False`, `Y=40→60`) |
| **`v1.3`** | A · Live-режим | P0 | `v1.2` | **Выполнено:** безопасный `Live Sync` (`Automatic`/`Manual`) для человека | **196/196** тестов (`11/11`) + живой прогон в nanoCAD 26 (`McpAgent` заблокирован, `SuppressSelfEvents=0`, `1× Ctrl+Z`, `partial_conflicts [538]`, `NVPAPPLY` для MCP сохранён) |
| **`v1.4`** | B · Dynamo | P1 | `v1.1` | Интерактивные контролы канвы, `Code Block` и 3D-вьюпорт | Ползунки, `LayerPicker`, группы, выражения `Code Block` и 3D-орбита с двусторонней подсветкой `узел ↔ объект DWG` |
| **`v1.5`** | B · Dynamo | P1 | `1.0.0` | Вложенные списки, `Lacing` и `List@Level` | Режимы `Shortest`/`Longest`/`CrossProduct`, `@L1–@L3` и `keepListStructure`; все 7 эталонных примеров `1.0.0` проходят без регрессий |
| **`v1.6`** | B · Dynamo | P1 | `v1.2`, `v1.5` | Инженерная библиотека узлов и нативный BIM/IFC | Булевы операции `Solid3d`, оформление (текст/размеры/блоки), CSV/XLSX и проверка `Graph.NanoCad.Bim` в коммерческом nanoCAD |
| **`v2.0`** | B · Dynamo | P1 | `v1.3`–`v1.6` | Встроенный хостинг в nanoCAD и экосистема пакетов | Автозагрузка `.bundle` и кнопка на ленте, менеджер пакетов с проверкой SHA-256, замеры на `10 000+` объектов, MSBuild/CI |

---

## 3. Фаза A · Live-режим (`v1.1`–`v1.3`)

### `v1.1` · Live Preview (WPF ↔ `TransientManager`) — **выполнено**

Цель — дать мгновенный визуальный отклик в окне nanoCAD при редактировании графа в WPF, не записывая ничего в базу DWG.

- **Реализовано:** [CadLivePreviewController.cs](../src/Graph.Editor.Wpf/CadLivePreviewController.cs) (`debounceMs = 60`, `leaseMs = 15000`, коалесцирование кадров, пауза при смене документа, автоочистка при смене графа и закрытии окна), кнопка **«Live CAD»** и индикатор статуса в [EditorView.cs](../src/Graph.Editor.Wpf/EditorView.cs) / [EditorActions.cs](../src/Graph.Editor.Wpf/EditorActions.cs), компактный ползунок `Number` (живой предпросмотр, один шаг `Undo` при отпускании).
- **Проверки:** `artifacts/v1.1` (Release, 0 предупреждений), **11/11 наборов, 186/186 проверок** (`Graph.Editor.Wpf.Tests`: `54/54`).
- **Живой прогон в nanoCAD `26.0.7714.4962` (`PID = 25596`, `nvp-cad-bridge-v1`):**
  - 2D `truss.json` (`10` кадров `half = 60..90`): `min = 8,39 мс`, `median = 16,25 мс`, `p95 = 147,39 мс` (первый холодный кадр).
  - 3D `frame-2floor.json` (`5` кадров `colH = 60..80`, `4` объекта): `min = 12,46 мс`, `median = 13,24 мс`, `p95 = 98,34 мс`.
  - Реальное окно `Graph.Editor.Wpf` по кнопке **Live CAD**: бейдж `CAD Live: Без имени0 · 3 об. · 17,2 мс`.
  - `modelEntityCount = 0 → 0`, `DBMOD = 1 → 1`, смена чертежа (`Ctrl+N`) → `DocumentMismatch` заблокирован (`DOCUMENT_MISMATCH_BLOCKED=True`).

---

### `v1.2` · Двусторонние события DWG и CAD-узлы — **выполнено**

Цель — замкнуть обратную связь **DWG → граф**, чтобы ручные изменения в чертеже автоматически обновляли зависимые узлы.

- **Реализовано:**
  - Поток событий `cad/events` и кольцевой буфер [CadEventModel.cs](../src/Graph.CadBridge/CadEventModel.cs) (`document_activated`, `document_closing`, `selection_changed`, `entity_modified`, `entity_erased`, `command_ended`) с асинхронным long-poll вне UI-диспетчера nanoCAD и конкурентным приёмом подключений (`SemaphoreSlim(4)`) в [CadBridgeTransport.cs](../src/Graph.CadBridge/CadBridgeTransport.cs).
  - Подписки `DocumentActivated`, `DocumentToBeDestroyed`, `CommandEnded`, `ObjectModified`, `ObjectErased` в [CadReadBridge.cs](../src/Graph.NanoCad/CadReadBridge.cs) без транзакций внутри обработчиков `Database`, с коалесцированием в `Application.Idle` и чистой отпиской в `NVPBRIDGESTOP`.
  - [CadContext.cs](../src/Graph.Core/CadContext.cs) (`CadContextSnapshot`, `CadEntityData`) и **7 новых встроенных узлов** (всего `63`): `SelectEntity`, `SelectEntitiesByLayer`, `GetEntityGeometry`, `GetEntityProps`, `GetBimProperty`, `FilterByLayer`, `FilterByBim` с выборочной инвалидацией кэша (`cadDocId`/`cadRevision` только в источниках).
  - Интеграция в [GraphDocument.cs](../src/Graph.Editing/GraphDocument.cs) / [Draft.cs](../src/Graph.Editing/Draft.cs) и реактивный цикл `EventLoopAsync` + `CadContextMapper` в [CadLivePreviewController.cs](../src/Graph.Editor.Wpf/CadLivePreviewController.cs).
- **Проверки:** `artifacts/v1.2` (Release, 0 предупреждений), **11/11 наборов, 190/190 проверок** (`Graph.Tests`: `32/32`, `Graph.CadBridge.Tests`: `12/12`, `Graph.Editor.Wpf.Tests`: `56/56`).
- **Живой прогон в nanoCAD `26.0.7714.4962` (`PID = 8344`, `nvp-cad-bridge-v1`):**
  - `_MOVE` опорного отрезка `Handle=536` (`0,0→100,0` на `+20` по `Y`) породил `entity_modified [536]` и `command_ended Move`.
  - Выборочный кэш при смене `CadContextSnapshot` (`rev 1 → 2`): `dyFromCache=True`, `entsFromCache=False`, пересчитанный предпросмотр сдвинулся `Y = 40 → 60` (`previewGen=2`).
  - `Ctrl+N` породил `document_activated` (`Без имени1`), `NVPBRIDGESTOP` остановил мост и отписался от событий (`V12_LIVE_VERIFY_PASS=True`).

---

### `v1.3` · Безопасный `Live Sync` (`Automatic` / `Manual` для человека) — **выполнено (Фаза A завершена)**

Цель — обеспечить режим `Automatic` по аналогии с Dynamo, не ослабляя защиту от несанкционированной записи AI/MCP-агентами.

- **Реализовано:**
  - Контракт `CadChangeOrigins` (`HumanLocal`, `McpAgent`, `ExternalTool`), методы `cad/live_sync_status` и `cad/live_sync`, коды `live_sync_forbidden` / `live_sync_disabled` и `ICadLiveSyncAdapter` в [CadBridgeProtocol.cs](../src/Graph.CadBridge/CadBridgeProtocol.cs), [CadBindingModel.cs](../src/Graph.CadBridge/CadBindingModel.cs), [CadBridgeTransport.cs](../src/Graph.CadBridge/CadBridgeTransport.cs) и [FakeCadReadAdapter.cs](../src/Graph.CadBridge/FakeCadReadAdapter.cs).
  - Команды `NVPLIVESYNC` / `NVPLIVESYNCSTOP` в [Commands.cs](../src/Graph.NanoCad/Commands.cs), проверка `CMDACTIVE == 0`, подавление обратной петли `SuppressSelfEventDepth`, автоотключение при смене/закрытии документа в [CadReadBridge.cs](../src/Graph.NanoCad/CadReadBridge.cs) и режим `skipConflicts` (`partial_conflicts`) в [CadSyncEngine.cs](../src/Graph.NanoCad/CadSyncEngine.cs).
  - Кнопка **«Auto Sync»**, дебаунс записи `300 мс` (при перетаскивании ползунка работает только быстрый `Live Preview` `60 мс`), повтор после `command_ended` и панель разрешения конфликтов («Сохранить правку DWG» / «Перезаписать из графа») в [CadLivePreviewController.cs](../src/Graph.Editor.Wpf/CadLivePreviewController.cs), [EditorView.cs](../src/Graph.Editor.Wpf/EditorView.cs) и [EditorActions.cs](../src/Graph.Editor.Wpf/EditorActions.cs).
  - **Инвариант L0–L4:** `Graph.Mcp.Server` не имеет доступа к `cad/live_sync`; запросы `McpAgent` и `ExternalTool` отклоняются с `live_sync_forbidden`.
- **Проверки:** `artifacts/v1.3` (Release, 0 предупреждений), **11/11 наборов, 196/196 проверок** (`Graph.CadBridge.Tests`: `13/13`, `Graph.Editor.Wpf.Tests`: `61/61`).
- **Живой прогон в nanoCAD `26.0.7714.4962` (`PID = 48700`, `nvp-cad-bridge-v1`):**
  - До `NVPLIVESYNC`: `HumanLocal` отклонён (`live_sync_disabled`).
  - После `NVPLIVESYNC`: `McpAgent` отклонён (`live_sync_forbidden`).
  - `HumanLocal` `60×35 → 80×50`: `created=3`, затем `created=0, updated=3`, те же `Handle=[536,537,538]`, `SELF_ENTITY_MODIFIED_COUNT=0` (петля подавлена).
  - `1× Ctrl+Z`: возврат к `(0,0),(60,35),(120,0)` с сохранением `[536,537,538]`.
  - MCP `cad_request_apply`: `pending_approval`, модель без изменений (`3`).
  - Ручной `_MOVE` только `base` (`Handle=538`): `partial_conflicts` (`updated=2, conflicts=1, paused=[538]`), затем явный `overwriteConflicts=true` → `applied` (`updated=1, conflicts=0`).
  - `NVPLIVESYNCSTOP`, `NVPBRIDGESTOP`, процессы закрыты (`V13_LIVE_VERIFY_PASS=True`).

---

## 4. Фаза B · Приближение к уровню Dynamo (`v1.4`–`v2.0`)

### `v1.4` · Интерактивная канва, `Code Block` и 3D-вьюпорт — **выполнено**

- **Реализовано:**
  - Безопасный парсер/вычислитель выражений без I/O, сети и рефлексии (`MaxExpressionLength = 2048`, `MaxOperations = 2048`, `MaxDepth = 64`, числа/строки/логика/тернарный `?:`, списки, диапазоны `a..b..step`, `sin`/`cos`/`tan`/`sqrt`/`abs`/`round`/`floor`/`ceil`/`min`/`max`/`pow`/`clamp`/`len`) в [CodeBlockEngine.cs](../src/Graph.Core/CodeBlockEngine.cs).
  - 7 новых узлов (`63 → 70`, категория `Ввод` без изменений): **«Контролы»** (`NumberSlider`, `IntegerSlider`, `Toggle`, `LayerPicker`, `Dropdown`) и **«Выражения»** (`CodeBlock`, `Formula`) в [NodeCatalog.cs](../src/Graph.Core/NodeCatalog.cs), [GraphDefinition.cs](../src/Graph.Core/GraphDefinition.cs), [GraphEngine.cs](../src/Graph.Core/GraphEngine.cs); обобщены проверки значений в [Draft.cs](../src/Graph.Editing/Draft.cs), [GraphDocument.cs](../src/Graph.Editing/GraphDocument.cs) и [GraphSession.cs](../src/Graph.Editing/GraphSession.cs).
  - Группы (`CanvasGroup`) и заметки (`CanvasNote`) в формате `.nvp` с сохранением совместимости `"Manual": null` для старых проектов в [NvpProject.cs](../src/Graph.Editing/NvpProject.cs) и [GraphMigrator.cs](../src/Graph.Editing/GraphMigrator.cs); `AlignNodes`, мультивыбор (`Ctrl+Click`), быстрый поиск `Ctrl+Space` и встроенные контролы в [Workspace.cs](../src/Graph.Editor.Wpf/Workspace.cs), [GraphCanvas.cs](../src/Graph.Editor.Wpf/GraphCanvas.cs), [EditorView.cs](../src/Graph.Editor.Wpf/EditorView.cs), [EditorActions.cs](../src/Graph.Editor.Wpf/EditorActions.cs) и [Ui.cs](../src/Graph.Editor.Wpf/Ui.cs).
  - Интерактивный 3D-вьюпорт (орбита, панорама, зум, орто/перспектива, изоляция выбранного узла, сброс, оси XYZ) в [Projection.cs](../src/Graph.Editor.Wpf/Projection.cs).
  - Кэш слоёв (`CachedLayers`), жёлтая подсветка выбранного узла в `TransientManager` (ACI 2) и обратный маппинг выделения DWG (`Handle → nodeId`) через `GetBindingsAsync` в [CadLivePreviewController.cs](../src/Graph.Editor.Wpf/CadLivePreviewController.cs).
- **Проверки:** `artifacts/v1.4` (Release, 0 предупреждений), **11/11 наборов, 204/204 проверок** (`Graph.Tests`: `33/33`, `Graph.Editing.Tests`: `24/24`, `Graph.Editor.Wpf.Tests`: `67/67`, `Graph.Mcp.Server.Tests`: `18/18`, `Graph.Release.Tests`: `9/9`).
- **Живой прогон в nanoCAD `26.0.7714.4962` (`PID = 49316`, `nvp-cad-bridge-v1`):**
  - `HumanLocal` sync `examples/truss.json`: `status=applied, created=3, bindings=[536->leftSlope, 537->rightSlope, 538->base]`.
  - `GetLayersAsync` (источник `LayerPicker`): `LAYERS (2): 0, Defpoints`.
  - `GetBindingsAsync` (обратная подсветка DWG → WPF): `BINDINGS (3): [536->leftSlope, 537->rightSlope, 538->base]`.
  - Граф `NumberSlider` (`50`) + `IntegerSlider` (`4.6→5`) + `Formula` (`x * 0.5 + y → 30`) + `CodeBlock` (`sqrt(3^2 + 4^2) → 5`) → `ShowPreviewAsync` (ACI 2): `entityCount=2, modelEntityCount=3` (без записи в DWG).
  - `ClearPreviewAsync`: `entityCount=0, modelEntityCount=3`, `NVPLIVESYNCSTOP`, `NVPBRIDGESTOP`, процесс закрыт (`V14_LIVE_VERIFY_PASS=True`).

---

### `v1.5` · Вложенные списки, `Lacing` и `List@Level` — **выполнено**

- **Реализовано:**
  - Детерминированный движок вложенных списков, режимов сопоставления `LacingMode` (`Auto`, `Shortest`, `Longest`, `CrossProduct`) и `List@Level` (`@L1`–`@L3` с флагом `keepListStructure`) в [ListEngine.cs](../src/Graph.Core/ListEngine.cs).
  - 7 новых узлов списков (`70 → 77`): `ListFlatten`, `ListTranspose`, `ListChop`, `ListGroupByKey`, `ListFilterByBoolMask`, `ListSortByKey`, `ListUniqueItems` в [NodeCatalog.cs](../src/Graph.Core/NodeCatalog.cs), совместимость списков со скалярными/списочными входами (`IsCompatible`), опциональные `lacing`/`inputLevels` в JSON v1 и ключе кэша в [GraphDefinition.cs](../src/Graph.Core/GraphDefinition.cs) и [GraphEngine.cs](../src/Graph.Core/GraphEngine.cs).
  - Команды `SetLacing` / `SetInputLevel`, сериализация JSON v1 / `.nvp`, `GraphSession`, `GraphMigrator` и JSON Schema (`graph://schema/version/1`) в [GraphCommands.cs](../src/Graph.Editing/GraphCommands.cs), [Draft.cs](../src/Graph.Editing/Draft.cs), [GraphDocument.cs](../src/Graph.Editing/GraphDocument.cs), [NvpProject.cs](../src/Graph.Editing/NvpProject.cs), [GraphSession.cs](../src/Graph.Editing/GraphSession.cs) и [GraphApplication.cs](../src/Graph.Editing/GraphApplication.cs).
  - Индикаторы `@L` и бейджи `S`/`L`/`×` на карточках, селекторы `Lacing` и `@L` в инспекторе и древовидный `TreeView` в `Watch` для вложенных списков в [Ui.cs](../src/Graph.Editor.Wpf/Ui.cs), [GraphCanvas.cs](../src/Graph.Editor.Wpf/GraphCanvas.cs) и [EditorActions.cs](../src/Graph.Editor.Wpf/EditorActions.cs).
- **Проверки:** `artifacts/v1.5` (Release, 0 предупреждений), **11/11 наборов, 207/207 проверок** (`Graph.Tests`: `34/34`, `Graph.Editing.Tests`: `25/25`, `Graph.Editor.Wpf.Tests`: `68/68`, `Graph.Mcp.Server.Tests`: `18/18`, `Graph.Release.Tests`: `9/9` — все 7 эталонных примеров `1.0.0` и миграции `.nvp` сохранены без изменений).
- **Живой прогон в nanoCAD `26.0.7714.4962` (`PID = 24488`, `nvp-cad-bridge-v1`):**
  - Граф `CodeBlock` (`0..100..50`, `0..60..30`) + `Point` (`crossProduct`) + `ListFlatten` + `Circle` (`allCircles=9`) + `ListFilterByBoolMask` (`filteredCircles=5`).
  - `HumanLocal` sync: `status=applied, created=9, uniqueHandles=9`.
  - `ShowPreviewAsync` (ACI 2) для 5 отфильтрованных окружностей: `entityCount=5, modelEntityCount=9, gen=1` (без записи в DWG).
  - `ClearPreviewAsync`: `entityCount=0, modelEntityCount=9`, `NVPLIVESYNCSTOP`, `NVPBRIDGESTOP`, процесс закрыт (`V15_LIVE_VERIFY_PASS=True`).

---

### `v1.6` · Инженерная библиотека узлов и нативный BIM/IFC — **выполнено**

- **Реализовано:**
  - 17 новых узлов (`77 → 94`): `Spline`, `Arc3D`, `Loft`, `Sweep`, `SolidUnion`, `SolidSubtract`, `SolidIntersect`, `Text` («Текст DWG»), `MText`, `DimensionAligned`, `Hatch`, `BlockInsert`, `BlockSetAttr`, `BlockGetAttr`, `TableFromBim`, `TableToCsv`, `TableFromCsv` в [EngineeringGeometry.cs](../src/Graph.Core/EngineeringGeometry.cs), [GeometryTypes.cs](../src/Graph.Core/GeometryTypes.cs), [NodeCatalog.cs](../src/Graph.Core/NodeCatalog.cs) и [GraphEngine.cs](../src/Graph.Core/GraphEngine.cs).
  - Обмен таблицами и спецификациями `CSV`/`JSON`/OpenXML `XLSX` с политикой L2 (`approval_required`, `access_denied`, CLI `table-export --approve` и `table-import`) в [TableExchange.cs](../src/Graph.Editing/TableExchange.cs) и [Program.cs](../src/Graph.Cli/Program.cs).
  - Расширение контракта [CadBindingModel.cs](../src/Graph.CadBridge/CadBindingModel.cs) / [CadBridgeProtocol.cs](../src/Graph.CadBridge/CadBridgeProtocol.cs), создание нативных DWG-объектов и временного предпросмотра в [CadPlan.cs](../src/Graph.NanoCad/CadPlan.cs), [CadSyncEngine.cs](../src/Graph.NanoCad/CadSyncEngine.cs), [CadTransientPreview.cs](../src/Graph.NanoCad/CadTransientPreview.cs) и отображение в WPF ([Ui.cs](../src/Graph.Editor.Wpf/Ui.cs), [Projection.cs](../src/Graph.Editor.Wpf/Projection.cs), [CadLivePreviewController.cs](../src/Graph.Editor.Wpf/CadLivePreviewController.cs)).
  - Изолированная опциональная сборка [Graph.NanoCad.Bim.dll](../src/Graph.NanoCad.Bim/BimAdapterCommands.cs) (`NVPBIMDIAG`, `NVPBIMEXPORT`) без добавления MultiCAD-ссылок в базовый `Graph.NanoCad.dll`; сборка добавлена в [build-local.ps1](../tools/build-local.ps1).
- **Проверки:** `artifacts/v1.6` (Release, 0 предупреждений, отдельная `Graph.NanoCad.Bim.dll`), **11/11 наборов, 211/211 проверок** (`Graph.Tests`: `35/35`, `Graph.Cli.Tests`: `7/7`, `Graph.Editing.Tests`: `26/26`, `Graph.Editor.Wpf.Tests`: `69/69`, `Graph.Release.Tests`: `9/9`).
- **Живой прогон в nanoCAD `26.0.7714.4962` (`PID = 36592`, `nvp-cad-bridge-v1`):**
  - `NETLOAD` `Graph.NanoCad.dll` и `Graph.NanoCad.Bim.dll` — ОК.
  - `NVPBIMDIAG` до синхронизации: `MULTICAD=AVAILABLE (mapimgd)`, `BIM_ACCESS=UNAVAILABLE`, `IFC_TYPE=UNAVAILABLE`, `DWG: total=0, nvpBim=0, nativeAecOrMc=0`.
  - `HumanLocal` sync 7 новых типов (`Spline`, `SolidOp3D`/`Subtract`+BIM, `Text`, `MText`, `DimensionAligned`, `Hatch` `ANSI31`, `BlockInsert` `MARK=K1`+BIM): `created=7, uniqueHandles=7` (`536`, `538`, `53B`, `53C`, `53D`, `53E`, `542`).
  - `NVPBIMDIAG` после синхронизации: `DWG: total=7, nvpBim=2, nativeAecOrMc=0`; `1× Ctrl+Z` — ОК.
  - CLI `table-export`/`table-import` (`.csv`, `.json`, `.xlsx`): `l2Blocked=True, roundTripOk=True`.
  - `NVPLIVESYNCSTOP`, `NVPBRIDGESTOP`, процесс закрыт (`V16_LIVE_VERIFY_PASS=True`). Подробности — в [матрице совместимости](compatibility-matrix.md).

---

### `v2.0` · Встроенный хостинг в nanoCAD и экосистема пакетов — **выполнено (дорожная карта `v1.1`–`v2.0` завершена)**

- **Реализовано:**
  - Автозагружаемый `.bundle` (`PackageContents.xml`, `tools/install-bundle.ps1`), точка входа `IExtensionApplication`, команды `NVPEDITOR` (автозапуск моста + `Graph.Editor.Wpf --live-cad`) и `NVPRIBBON` (безопасный fallback при недоступном API ленты) в [NvpHostExtension.cs](../src/Graph.NanoCad/NvpHostExtension.cs), [Program.cs](../src/Graph.Editor.Wpf/Program.cs) и [PackageContents.xml](../bundle/NanoCadVisualProgramming.bundle/PackageContents.xml).
  - Менеджер пакетов расширений (`SemVer`, `nvp-package.json`, проверка SHA-256, зависимости, доверенный источник, `Install`/`Update`/`SetEnabled`/`Uninstall`/`VerifyIntegrity`) в [PackageManager.cs](../src/Graph.Core/PackageManager.cs), [PackageRepository.cs](../src/Graph.Editing/PackageRepository.cs), CLI `packages` ([Program.cs](../src/Graph.Cli/Program.cs)) и диалоге «Пакеты» ([EditorView.cs](../src/Graph.Editor.Wpf/EditorView.cs), [EditorActions.cs](../src/Graph.Editor.Wpf/EditorActions.cs)); генерация `extensions/nvp-package.json` в [build-local.ps1](../tools/build-local.ps1).
  - Инкрементальный пересчёт только грязного подграфа (`ComputeDirtyCone`, `previousTrace` / `dirtyNodes`, `ComputedNodeCount` / `CachedNodeCount`) в [GraphEngine.cs](../src/Graph.Core/GraphEngine.cs), [Draft.cs](../src/Graph.Editing/Draft.cs) и [GraphDocument.cs](../src/Graph.Editing/GraphDocument.cs).
  - Повышение версии до **`2.0.0`** ([Directory.Build.props](../Directory.Build.props), [McpServer.cs](../src/Graph.Mcp.Server/McpServer.cs)), обновление [package-release.ps1](../tools/package-release.ps1), решение [NanoCadVisualProgramming.sln](../NanoCadVisualProgramming.sln), CI [.github/workflows/ci.yml](../.github/workflows/ci.yml) и отчёт [v2.0-benchmarks.md](v2.0-benchmarks.md).
- **Проверки:** `artifacts/v2.0` (Release, 0 предупреждений), **11/11 наборов, 215/215 проверок** (`Graph.Extensions.Tests`: `14/14`, `Graph.Editor.Wpf.Tests`: `70/70`, `Graph.Reliability.Tests`: `9/9` — `10 800` объектов, `4` пересчитано / `72` из кэша за `8.92 мс`).
- **Живой прогон в nanoCAD `26.0.7714.4962` (`PID = 11744`, `v20_live_verify.ps1`):**
  - `install-bundle.ps1`: `BUNDLE_OK=True`.
  - CLI `packages` (`install`/`list`/`verify`/`disable`/`enable`/`uninstall` с реальным SHA-256 `998afdf4ba64...`): `PACKAGES_OK=True`.
  - `NETLOAD` `Graph.NanoCad.dll`, `NVPRIBBON`: `NVPRIBBON|FALLBACK` (без падения при `mt.dll`).
  - `NVPEDITOR`: `NVPEDITOR|OK|pipe=nvp-cad-bridge-v1|docId=9ff1bf15ec274ef2a26d57f9b6556a6d|pid=32740`, `AUTO_BRIDGE_PING: protocol=1`.
  - Процессы закрыты (`V20_LIVE_VERIFY_PASS=True`).

---

## 5. Ключевые технические риски и способы снижения

| Риск | Влияние | Как снижаем |
| --- | --- | --- |
| Потокобезопасность и контекст API nanoCAD | Падения хоста при асинхронном доступе к `Database` | Все обращения к `Database` и `Transaction` — только в главном потоке (`Idle`/команда); вне его передаются неизменяемые снимки DTO |
| Запись во время активной команды (`CMDACTIVE != 0`) | Порча стека `Undo` или исключение `eCommandInProgress` | Строгая проверка `CMDACTIVE == 0` и откладывание пакета `Auto Sync` в очередь до `CommandEnded` |
| Бесконечная петля `Auto Sync ↔ ObjectModified` | Зависание и рост `Undo` | Флаг `SuppressSelfEvents` и сравнение отпечатка геометрии перед постановкой задачи на пересчёт |
| Различия редакций nanoCAD (некоммерческая vs BIM/коммерческая) | Недоступность части MultiCAD/IFC-типов | Вынос нативных BIM-типов в отдельную сборку `Graph.NanoCad.Bim` с предварительной проверкой через `NVPDIAG3D` |
| Дробление `Undo` при движении слайдера | Десятки мелких шагов отмены на одно изменение | Коалесцирование в `Live Sync` по завершении перетаскивания или паузе `~300 мс` |
| Регрессия безопасности AI-агентов | Самопроизвольная запись агентом в DWG | Неизменное правило `ChangeOrigin`: `Auto Sync` закрыт для `McpAgent` контрактными и интеграционными тестами |

---

## 6. Следующий шаг

**Вся дорожная карта `v1.1`–`v2.0` (Фаза A и Фаза B) полностью завершена** и подтверждена автотестами и живыми прогонами в nanoCAD `26.0.7714.4962`. Релизный пакет **`nvp-2.0.0-win-x64.zip`** собран и проверен контрольными суммами.
