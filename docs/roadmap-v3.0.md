# Дорожная карта развития: v2.1 → v3.0 (автономное 3D-ядро уровня Dynamo Sandbox)

Документ продолжает [основную дорожную карту](../ROADMAP.md) и завершённый цикл [v1.1 → v2.0](roadmap-v2.0.md) после релиза **`2.0.0`** (коммит `7a948a9`). Главная цель нового цикла — внедрить **полноценное автономное 3D-ядро (B-Rep / NURBS)** по архитектуре **Dynamo Sandbox**: программа должна работать с точной 3D-геометрией, визуализировать затенённую сцену, выполнять булевы операции и экспортировать CAD/BIM-форматы **полностью отдельно от nanoCAD**, а при подключении к nanoCAD — обмениваться точными телами без потери геометрии, привязок и безопасности **L0–L4**.

---

## 1. Отправная точка (`2.0.0`), аудит пробелов и целевая модель

### Что уже подтверждено в `2.0.0`
- **Ядро `Graph.Core`:** `94` встроенных узла (`2D`, `3D`, `BIM`, контролы, `CodeBlock`, списки/`Lacing`/`List@Level`, оформление, таблицы), инкрементальный пересчёт грязного конуса (`ComputeDirtyCone`), нулевые внешние зависимости.
- **Производительность и масштаб ([v2.0-benchmarks.md](v2.0-benchmarks.md)):** на сценарии `10 800` объектов (`76` узлов) изменение одной ветки пересчитывает `4` узла (`72` из кэша, `94.7%`) за **`8.92 мс`**; планирование правки `100` из `10 800` объектов в `CadPlanEngine` занимает **`34.02 мс`** при `0` дубликатов `Handle`.
- **Live-интеграция и хостинг nanoCAD 26:** `Live Preview` (`TransientManager`), двусторонние события `cad/events`, безопасный `Live Sync` (`HumanLocal` разрешён, `McpAgent` заблокирован кодом `live_sync_forbidden`), `.bundle` (`NVPEDITOR`, `NVPRIBBON`), `Graph.NanoCad.Bim.dll` (`NVPBIMDIAG`/`NVPBIMEXPORT`).
- **Экосистема:** `PackageManager` (`SemVer`, SHA-256), `TableExchange` (`CSV`/`JSON`/`XLSX` с политикой L2), `215/215` автономных проверок (`11/11` наборов), проверенный релиз `nvp-2.0.0-win-x64.zip`.

### Честный аудит текущего 3D-слоя, MCP и хостинга

| Подсистема | Что есть сейчас | Чего не хватает для уровня Dynamo Sandbox |
| --- | --- | --- |
| **Геометрия `Graph.Core`** ([GeometryTypes.cs](../src/Graph.Core/GeometryTypes.cs), [EngineeringGeometry.cs](../src/Graph.Core/EngineeringGeometry.cs)) | Неизменяемые записи параметров (`Point2/3`, `Segment`, `Circle2`, `Arc2`, `Polyline2/3`, `Box3`, `Extrusion3`, `Spline2` по Catmull-Rom, `Arc3` с дискретизацией, `SolidOp3`). Объём `Loft` — усечённая пирамида; `Sweep` — `area × spineLen`; булевы операции `Union`/`Subtract`/`Intersect` — **оценка по AABB** (`ox * oy * oz`) | Настоящего **B-Rep** (вершины, рёбра, петли, грани, оболочки), поверхностей **NURBS**, `Plane`/`Vector3`/`Matrix4x4`/`CoordinateSystem`, `Mesh`, точных пересечений кривых и поверхностей, проверок валидности/замкнутости/самопересечений и точных массо-инерционных характеристик |
| **3D в `Graph.NanoCad`** ([CadSyncEngine.cs](../src/Graph.NanoCad/CadSyncEngine.cs)) | Создание `Solid3d` через ACIS/Teigha nanoCAD для `Box3D` (выдавливание прямоугольника для обхода смещений `CreateBox`), `Extrusion3D` и `BooleanOperation` (с тихим fallback в AABB-бокс при исключении) | `Loft` и `Sweep` в `CreateSolidOp` **всегда** падают в AABB `Box3d`; автономный режим без nanoCAD не имеет доступа к `Solid3d` вообще |
| **3D-вьюпорт WPF** ([Projection.cs](../src/Graph.Editor.Wpf/Projection.cs)) | Интерактивная каркасная проекция (`Yaw`, `Pitch`, `Zoom`, `Pan`, орто/перспектива, изоляция выбранного узла, оси XYZ) | Затенённый рендер (`Mesh`/освещение/материалы/прозрачность), секущие плоскости, рёбра B-Rep, выбор граней и тел кликом, `Preview On/Off` на узел |
| **MCP-сервер** ([McpServer.cs](../src/Graph.Mcp.Server/McpServer.cs)) | `stdio` + Streamable HTTP (Bearer, Origin, SSE, `413`/`429`), согласование протоколов до `2026-07-28`, `cad_plan_changes` и `cad_request_apply` | 4 разрыва с `v1.4`–`v2.0`: (1) `ParseAddNode` принимает значения только для `Number`/`Boolean`/`String` (нет `v1.4` контролов и `CodeBlock`); (2) `CommandSchema`/`ParseCommands` не содержат `setLacing`/`setInputLevel`; (3) `ToSyncEntities` пропускает `v1.6`-сущности (`Spline`, `Arc3D`, `SolidOp3D`, `Text`, `Dimension`, `Hatch`, `BlockInsert`); (4) нет инструментов для таблиц и пакетов, а также `Tool Annotations`, `outputSchema`, `resources/subscribe`, PNG-превью, `roots/list`, `elicitation` |
| **Хостинг и BIM** ([NvpHostExtension.cs](../src/Graph.NanoCad/NvpHostExtension.cs), [compatibility-matrix.md](compatibility-matrix.md)) | `NVPEDITOR` работает стабильно; `NVPRIBBON` перехватывает ошибку загрузки `mt.dll` и уходит в безопасный fallback | Нативный `.cuix` внутри `.bundle` вместо динамического вызова ленты; док-панель `PaletteSet`; коммерческий BIM/IFC (в некоммерческом nanoCAD 26 `BIM_ACCESS=UNAVAILABLE`, `IFC_TYPE=UNAVAILABLE`) |
| **Среда сборки** ([Directory.Build.props](../Directory.Build.props)) | Windows x64, `.NET 6.0.11`, сборка Roslyn C# 10 (`tools/build-local.ps1`), локального `.NET SDK` нет | Учёт `.NET 6` EOL (оценка миграции на `.NET 8` в `v3.0`) и раздельная поставка нативных C++/x64-библиотек ядра, чтобы сохранить быструю локальную сборку C# |

### Целевой принцип: **Dynamo Sandbox**
В **Dynamo** вычислительная и геометрическая часть (`LibG` поверх `ASM`) отделена от Revit: пользователь запускает `Dynamo Sandbox` на чистой машине без установленного Revit, строит сложные 3D-модели, проверяет пересечения и выгружает геометрию; подключение к Revit выступает **транспортным и BIM-слоем**. В **NVP `3.0`** принимается та же модель:
- **Standalone (`NVP Desktop` / `CLI` / `MCP` / `CI`):** полное 3D-ядро, точные кривые/поверхности/тела, затенённый вьюпорт, анализ масс и коллизий, импорт/экспорт `STEP`/`IGES`/`BREP`/`STL`/`OBJ`/`glTF` **без nanoCAD**.
- **Connected (`nanoCAD Live`):** двусторонний мост `nvp-cad-bridge-v1`, передача точных тел в `Solid3d` (`Handle` + `Xrecord`, `1× Ctrl+Z`), привязка к слоям/блокам/BIM-свойствам и соблюдение **L0–L4**.

---

## 2. Выбор 3D-ядра и стратегия абстракции

Чтобы не привязываться навсегда к одному движку и сохранить лёгкость `Graph.Core`, вводится единый контракт **`IGeometryKernel`**, а выбор основного автономного ядра определяется по матрице:

| Вариант | Точный B-Rep / NURBS | Булевы, `Loft`, `Sweep`, `Fillet`, `Shell` | Обмен `STEP` / `IGES` / `BREP` | Работа без nanoCAD | Лицензия и стоимость | Роль в архитектуре NVP |
| --- | :---: | :---: | :---: | :---: | --- | --- |
| **A. OpenCASCADE (OCCT)** через тонкий C ABI / P/Invoke (`Graph.Geometry.Occt`) | Да | Да (промышленный уровень) | Да (встроенные трансляторы) | **Да** | LGPL-2.1 (бесплатно при динамической линковке) | **Основное автономное 3D-ядро** (ближайший open-source аналог `LibG`/`ASM`) |
| **B. Managed mesh-ядро** (`geometry3Sharp` / `Manifold`) | Нет (только полигональные сетки) | Только mesh-булевы и офсеты | Нет (`STL`/`OBJ` без NURBS) | Да | MIT / Apache-2.0 | **Опциональный вспомогательный бэкенд** (быстрые воксели, триангуляция, `Decimate`, 3D-печать) |
| **C. Чистый C# + делегирование nanoCAD** (ACIS/Teigha) | Только при запущенном nanoCAD | Только при запущенном nanoCAD | Через DWG/SAT хоста | **Нет** | Требует лицензии nanoCAD | **Сохраняется как облегчённый режим `Graph.Geometry.Basic`** для лёгких 2D/CI-задач и обратной совместимости |
| **D. Коммерческие ядра** (`C3D`, `Parasolid`, `ACIS`) | Да (высший промышленный класс) | Да | Да (`STEP`/`SAT`/`Parasolid`) | Да (при наличии SDK/лицензии) | Высокая стоимость, закрытое распространение | **Будущий подключаемый плагин** (особенно **`Graph.Geometry.C3D`**, родственный экосистеме nanoCAD) |

### Решение
1. **Базовое автономное ядро `v3.0` — OpenCASCADE (`OCCT`)** в виде изолированного нативного x64-адаптера `nvp_occt_bridge.dll` + C#-библиотеки `Graph.Geometry.Occt`.
2. **Обязательная абстракция `IGeometryKernel`** в `Graph.Core` — по аналогии со связкой `ProtoGeometry` → `LibG`: узлы графа не вызывают OCCT напрямую, поэтому в будущем можно подключить коммерческий **`Graph.Geometry.C3D`** (для 100%-го совпадения допусков с российским САПР/BIM) или лёгкий **`Graph.Geometry.Basic`** без переписывания графов и узлов.
3. **Раздельная поставка (как `Graph.NanoCad.Bim.dll`):** базовые пакеты `Graph.Core`, `Graph.Cli` и `Graph.Mcp.Server` остаются чистыми управляемыми сборками; нативное ядро ставится как опциональный x64-модуль / пакет `nvp-geometry-occt`.

> [!NOTE]
> **Требования LGPL-2.1 для OpenCASCADE:** динамическая линковка (отдельные DLL `TK*.dll` и `nvp_occt_bridge.dll`), сохранение текста лицензии/уведомлений в поставке, возможность пользователю заменить DLL OCCT на совместимую сборку и отсутствие статического встраивания кода OCCT в закрытые модули.

---

## 3. Целевая архитектура (аналог Dynamo `ProtoGeometry` / `LibG`)

```mermaid
flowchart TB
    subgraph Clients["Клиенты (Standalone и Connected)"]
        WPF["Graph.Editor.Wpf (Затенённый 3D-вьюпорт + Player)"]
        CLI["Graph.Cli (headless расчёт, STEP/IFC, CI)"]
        MCP["Graph.Mcp.Server (stdio / HTTP, L0–L4)"]
    end

    subgraph Core["Чистый управляемый слой (без native / WPF / CAD)"]
        GC["Graph.Core (узлы, Data Trees, CodeBlock, кэш)"]
        IGK["IGeometryKernel + непрозрачные Handle"]
        BASIC["Graph.Geometry.Basic (C#-записи v1–v2)"]
    end

    subgraph Worker["Изоляция сбоев и лимитов (опц. out-of-process)"]
        GW["Graph.Geometry.Worker (Named Pipe / IPC, watchdog)"]
    end

    subgraph Backends["Сменные 3D-бэкенды"]
        OCCT["Graph.Geometry.Occt (nvp_occt_bridge.dll + OCCT x64)"]
        MESH["Graph.Geometry.Mesh (опц. Manifold / geometry3Sharp)"]
        C3D["Graph.Geometry.C3D (будущий коммерческий адаптер)"]
    end

    subgraph Exchange["Автономный обмен форматами"]
        FMT["STEP / IGES / BREP / STL / OBJ / glTF / IFC 4.3"]
    end

    subgraph Host["Подключённый хост nanoCAD (опционально)"]
        BR["Graph.CadBridge (nvp-cad-bridge-v1)"]
        NC["Graph.NanoCad (ACIS/Teigha Solid3d, Xrecord, 1× Ctrl+Z)"]
        BIM["Graph.NanoCad.Bim (MultiCAD / коммерческий BIM)"]
    end

    WPF --> GC
    CLI --> GC
    MCP --> GC
    GC --> IGK
    IGK --> BASIC
    IGK --> GW
    GW --> OCCT
    GW --> MESH
    GW --> C3D
    OCCT --> FMT
    C3D --> FMT
    WPF -.-> BR
    MCP -.-> BR
    BR --> NC
    NC --> BIM
    FMT -. "Точный B-Rep sync" .-> NC
```

### Ключевые инженерные контракты

1. **Непрозрачные детерминированные дескрипторы (`Handle`):**
   - `CurveHandle`, `SurfaceHandle`, `SolidHandle`, `MeshHandle`, `TopologyHandle` (ссылки на `Face`/`Edge`/`Vertex` с устойчивым локальным ключом).
   - Подсчёт ссылок и детерминированное освобождение нативной памяти (`Dispose` при вытеснении из кэша, пересчёте ветки и закрытии документа).
   - Поля `KernelId` + `KernelVersion` + `LinearTolerance` входят в ключ кэша узлов (`NodeCacheKey`), исключая смешение результатов от разных ядер.

2. **Политика единиц измерения и допусков:**
   - Явная единица сцены (`mm`, `cm`, `m`), внутренний линейный допуск по умолчанию **`1e-6`**, угловой **`1e-9 rad`** (настраиваемые на уровне документа).
   - При обмене с `DWG`/`STEP`/`IFC` выполняется явная конвертация единиц с фиксацией масштаба в метаданных.

3. **Изоляция сбоев и бюджеты ресурсов (`Graph.Geometry.Worker`):**
   - Нативные операции C++ (булевы, `Fillet`, `Loft`, импорт чужого `STEP`) могут падать или зависать на вырожденной геометрии.
   - По умолчанию тяжёлые операции выполняются в выделенном процессе `Graph.Geometry.Worker` (IPC по `Named Pipe` + бинарный буфер для тесселяции): сегфолт в OCCT **не роняет WPF и не роняет nanoCAD**.
   - Лимиты: таймаут одной операции (watchdog + отмена `CancellationToken`), `MaxBodies`, `MaxTriangles`, `MaxNativeMemoryMb`, автоматический перезапуск воркера с понятной ошибкой конкретного узла.
   - Для быстрых проверок и малых графов сохраняется режим `InProcess`.

4. **Поточная и вычислительная безопасность:**
   - Вычисления геометрии выполняются вне UI-потока WPF и вне главного потока nanoCAD; вьюпорт получает только готовые неизменяемые буферы тесселяции (`positions`, `normals`, `indices`, `edgePolylines`).
   - В `Graph.Core` по-прежнему **запрещены** файловый I/O, сеть, рефлексия и прямые вызовы native-DLL.

5. **Стратегия сборки в среде без локального `.NET SDK`:**
   - Тонкая C-обёртка `native/nvp_occt_bridge` (CMake, чистый `extern "C"` ABI) собирается в GitHub Actions CI (или отдельном C++-окружении) и публикуется как версионированный x64-артефакт с контрольной суммой SHA-256.
   - Управляемые сборки `Graph.Geometry.Contracts`, `Graph.Geometry.Occt` и `Graph.Geometry.Worker` совместимы с текущей локальной сборкой Roslyn C# 10 ([build-local.ps1](../tools/build-local.ps1)) и с `NanoCadVisualProgramming.sln` (MSBuild в CI).

---

## 4. Поэтапная дорожная карта (`v2.1` → `v3.0`)

### Сводная таблица этапов

| Этап | Фаза | Приоритет | Зависимости | Ключевой результат | Измеримый критерий приёмки |
| --- | --- | :---: | --- | --- | --- |
| **`v2.1`** | База | P0 | `2.0.0` | Закрытие 4 пробелов MCP + математическое ядро (`Plane`/`Matrix4x4`/`Units`) | Все `94` узла доступны через MCP; `v1.6`-сущности планируются в `cad_plan_changes`; `resources/subscribe` и PNG-превью работают; тесты `Matrix4x4`/`Plane`/`Units` зелёные |
| **`v2.2`** | Ядро | P0 | `v2.1` | `IGeometryKernel`, `Graph.Geometry.Worker`, первичный `Graph.Geometry.Occt` + честные `Loft`/`Sweep` в `CadSyncEngine` | Spike OCCT считает точный `Solid` + `Boolean` + `STEP` вне nanoCAD; принудительное убийство воркера восстанавливается без падения WPF; `Loft`/`Sweep` больше не падают в AABB |
| **`v2.3`** | Кривые | P1 | `v2.2` | Точные 2D/3D кривые (`NURBS`, `PolyCurve`), `Offset`/`Fillet`/`Trim`/`Join`, пересечения | Точные `Curve×Curve` и `Curve×Plane` до `1e-6`; длина/касательная/кривизна аналитических дуг и сплайнов совпадает с формулами |
| **`v2.4`** | Поверхности и данные | P1 | `v2.3` | `Surface`/`NURBS`, `Mesh` и **Data Trees** (`Graft`, `Simplify`, `ShiftPaths`, `PathMapper`, `FlipMatrix`) | Построение `Surface.ByLoft`/`Revolve`/`Sweep`/`Patch`, UV-панелизация, `Delaunay`/`Voronoi`; сложные деревья путей `{0;1}` детерминированы |
| **`v2.5`** | B-Rep | P0 | `v2.3`, `v2.4` | Точный B-Rep: булевы, `Loft`/`Sweep`/`Revolve`/`Fillet`/`Chamfer`/`Shell`/`Split`, массы и `ClashDetect` | Объём сферы, цилиндра и колонны с вырезом совпадает с аналитикой в пределах **`1e-4%`**; AABB-оценка удалена из `OCCT`-режима; `ClashDetect` находит реальные пересечения тел |
| **`v2.6`** | 3D UX | P1 | `v2.5` | Затенённый 3D-вьюпорт WPF, `Preview On/Off` на узел, секущие плоскости, `Freeze`/`Relay`/diff графов | Работа без nanoCAD со светотенью, прозрачностью, рёбрами B-Rep и клик-выбором грани/тела (`WPF ↔ DWG`); не менее 60 FPS на `1000` тесселированных тел |
| **`v2.7`** | Обмен и Player | P1 | `v2.5`, `v2.6` | Автономные `STEP`/`IGES`/`BREP`/`STL`/`OBJ`/`glTF` (L2), точная передача B-Rep в nanoCAD, **NVP Player**, лента `.cuix` | Круговой экспорт/импорт `STEP AP242` и передача не-прямоугольных `Loft`/`Sweep` в `Solid3d` (`1× Ctrl+Z`, `0` дублей); `NVP Player` открывает форму без канвы; нет fallback `mt.dll` |
| **`v2.8`** | Скрипты и дизайн | P2 | `v2.5`, `v2.7` | Безопасный Script Node (C#/Python), `Parameter Sweep`, многокритериальная оптимизация, AI-итерации | Песочница без I/O/сети с API `IGeometryKernel`; `graph_sweep` и `graph_diagnose_fix` в MCP; визуальная самопроверка через PNG |
| **`v3.0`** | Релиз | P0 | `v2.1`–`v2.8` | Промышленный релиз: оценка `.NET 8`, `IFC 4.3`, адаптер `C3D` (контракт/пилот), `PaletteSet`, подписанный реестр | `1000+` B-Rep тел в стресс-тесте без утечек памяти; полный регресс-прогон `215+` старых тестов; проверенный архив `nvp-3.0.0-win-x64.zip` |

---

### `v2.1` · Выравнивание MCP и фундамент 3D-математики

**Часть А — устранение разрывов [McpServer.cs](../src/Graph.Mcp.Server/McpServer.cs):**
- Расширить `ParseAddNode` для всех узлов `v1.4` (`NumberSlider`, `IntegerSlider`, `Toggle`, `LayerPicker`, `Dropdown`, `CodeBlock`, `Formula`).
- Добавить `setLacing` и `setInputLevel` в `CommandSchema` и `ParseCommands` (команды уже есть в `Graph.Editing`).
- Обновить `ToSyncEntities` и `EvaluationReport` для всех сущностей `v1.6` (`Splines`, `Arcs3D`, `Solids3D`, `Texts`, `Dimensions`, `Hatches`, `Blocks`) и метрик инкрементального кэша.
- Добавить инструменты чтения/планирования для `TableExchange` (`table_from_bim`, `table_export_proposal` с L2-подтверждением) и `PackageRepository` (`packages_list`, `packages_discover`).
- Современные возможности MCP: `Tool Annotations` (`readOnlyHint`, `destructiveHint`, `idempotentHint`), `outputSchema`, `resources/subscribe` (трансляция `cad/events` с фильтрацией), растровый PNG-контент (`image`) в `graph_preview` и поддержка `roots/list`.

**Часть Б — чистая 3D-математика в `Graph.Core`:**
- Типы: `Vector3`, `Quaternion`, `Matrix4x4` (аффинные преобразования, инверсия, ортогонализация), `Plane`, `CoordinateSystem`, `Ray3`, `BoundingBox3` (расширение/объединение/пересечение), `UnitSystem` (`mm`/`cm`/`m`, явные коэффициенты).
- Узлы трансформации: `Transform`, `CoordinateSystem.ByOriginVectors`, `Plane.ByOriginNormal`, `Plane.ByThreePoints`, `Translate`, `Rotate`, `Scale`, `Mirror`.
- Никаких нативных зависимостей на этом шаге — полная совместимость со старыми графами `1.0`–`2.0`.

---

### `v2.2` · Контракт `IGeometryKernel`, процесс-воркер и первичное подключение OCCT

- **Контракты:** интерфейс `IGeometryKernel` (фабрики примитивов, кривых, тел, тесселяции, свойств масс, обмена, диагностики), реестр `GeometryKernelRegistry`, профили `Basic` и `Occt`.
- **Нативный мост (`native/nvp_occt_bridge`):** стабильный C ABI (`extern "C"`), отсутствие утечек исключений C++ через границу DLL, единая кодировка UTF-8 и коды ошибок (`nvp_status`).
- **Сборка `Graph.Geometry.Occt`:** P/Invoke-обёртки над `nvp_occt_bridge.dll`, обёртки `SafeHandle`, `IDisposable`, пул сессий и учёт `KernelId`/`KernelVersion` в `NodeCacheKey`.
- **Изоляция `Graph.Geometry.Worker`:** запуск воркера по `Named Pipe`, протокол запросов с отменой (`CancellationToken`), watchdog-таймаут, перезапуск после аварийного завершения и передача бинарного меша.
- **Улучшение подключённого режима:** реализовать настоящие `Loft` и `Sweep` в `Graph.NanoCad/CadSyncEngine.cs` (через `Solid3d.CreateLoftedSolid` / `CreateSweptSolid` с проверкой в живом nanoCAD 26), убрав безусловный fallback в AABB-бокс и сохранив явную диагностику при ошибке.

---

### `v2.3` · Точные кривые и аналитическая геометрия

- Типы и узлы кривых: `Line`, `Arc` (по 3 точкам, центр-радиус-угол, касательная), `Circle`, `Ellipse`, `NurbsCurve` (контрольные точки, веса, узловой вектор, степень), `PolyCurve` (составной контур).
- Анализ кривых: `PointAtParameter`, `PointAtLength`, `TangentAt`, `NormalAt`, `FrameAt` (Френе / минимальное кручение), `CurvatureAt`, `Length`, `ClosestPointTo`, `DivideByCount`, `DivideByLength`.
- Операции: `Offset` (2D/на плоскости), `Fillet`/`Chamfer`, `Trim`/`Extend`/`Split`, `Join`, `ProjectOntoPlane`, `Reverse`, `Simplify`.
- Точные пересечения: `Intersect` (`Curve × Curve`, `Curve × Plane`), `DistanceTo`, проверка планарности, замкнутости, самопересечения и ориентации (CW/CCW).

---

### `v2.4` · Поверхности (`NURBS`), `Mesh` и Data Trees

- **Поверхности (`Surface`):** `ByLoft`, `ByExtrude`, `ByRevolve`, `BySweep`, `ByPatch` (планарный и непланарный контур), `TrimByCurves`, `Offset`, `Thicken` (переход к B-Rep телу), `SplitByPlane`.
- **UV-анализ и панелизация:** `PointAtUV`, `NormalAtUV`, `CurvatureAtUV` (гауссова/средняя), `IsoCurve`, `PanelizeQuad`/`PanelizeTri` для фасадных и параметрических конструкций.
- **Сетки (`Mesh`):** `ByVerticesIndices`, `Tessellate` (с заданными `linearDeflection` и `angularDeflection`), `Delaunay`, `Voronoi` (2D и на поверхности), `Decimate`, `Smooth`, `CheckWatertight`, `Volume`, `Boolean` (опц. через `Manifold` для быстрых сеток/3D-печати).
- **Data Trees (паритет с Grasshopper):** адресация ветвей `{0;1;2}`, узлы `TreeGraft`, `TreeFlatten`, `TreeSimplify`, `TreeShiftPaths`, `TreeFlipMatrix`, `TreeSplit`, `PathMapper` (безопасные шаблоны без рефлексии), визуализация деревьев путей в `Watch`.

---

### `v2.5` · Точный B-Rep, булевы операции, свойства масс и `ClashDetect`

- **Примитивы тел:** `Box`, `Cylinder`, `Cone`, `Sphere`, `Torus`, `Prism`, `Polyhedron`.
- **Конструирование:** точные `Extrude` (прямой, с уклоном), `Revolve`, `Loft` (с направляющими рельсами и замкнутостью), `Sweep` (по произвольной 3D-кривой), `Thicken` поверхности.
- **Булевы и модификация:** точные `Solid.Union`, `Solid.Subtract`, `Solid.Intersect` (с поддержкой списков инструментов и сохранением BIM-метаданных), `SplitByPlane`/`SplitBySolid`, `FilletEdges`, `ChamferEdges`, `Shell` (полая оболочка), `DraftAngle`.
- **Топологические запросы:** `Faces`, `Edges`, `Vertices` (с фильтрами по нормали, площади, длине, типу поверхности), что открывает сценарии вроде «выбрать все верхние горизонтальные грани и снять фаску».
- **Метрики и проверки:** точные `Volume`, `SurfaceArea`, `Centroid`, `TightBoundingBox`, `MomentsOfInertia`, `CheckValidity` (`BRepCheck_Analyzer`), `IsClosed`, `DistanceTo`, **`ClashDetect`** (матрица пересечений `A × B` с возвратом объёма коллизии, AABB-префильтром и `Solid`-проверкой).
- **Режим совместимости:** при отсутствии `Graph.Geometry.Occt` граф явно предупреждает о переходе на `Graph.Geometry.Basic` (никаких «тихих» подмен точного расчёта на AABB).

---

### `v2.6` · Затенённый 3D-вьюпорт WPF и UX графа уровня Dynamo / Grasshopper

- **Затенённый 3D-рендер:** выбор технологии на прототипе (`HelixToolkit.Wpf.SharpDX` / DirectX 11 или встроенный `Viewport3D` для нулевых внешних зависимостей) с поддержкой:
  - триангуляции напрямую из буферов `IGeometryKernel`,
  - освещения (`PBR`/`Phong`), граней B-Rep (тонкий чёрный контур), прозрачности для выбранных/фоновых узлов,
  - секущих плоскостей (`Section Plane` по X/Y/Z и произвольной `Plane`),
  - отображения нормалей, `BoundingBox`, осей и размерных отметок.
- **Интерактивность сцены:** `Preview On/Off` на каждом узле, `Zoom to Fit` / `Zoom to Selected`, выбор тела/грани/ребра кликом с двусторонней подсветкой `3D-вьюпорт ↔ карточка узла ↔ Handle DWG`.
- **UX канвы графа:**
  - `Freeze` узла (остановка пересчёта и вывода ветки),
  - `Relay` / `Portal` (аккуратные именованные шины без паутины проводов),
  - редактирование вложенных подграфов **на месте** (breadcrumb + возврат),
  - поиск и навигация по `Warning`/`Error`, цветовая индикация стоимости вычисления (`heatmap` по мс),
  - визуальный diff двух версий графа (для PR и приёмки AI-предложений).

---

### `v2.7` · Автономный обмен CAD/BIM-форматами, `NVP Player` и нативная лента

- **Автономный импорт/экспорт (без nanoCAD, с политикой L2 для записи файлов):**
  - **Точный B-Rep:** `STEP` (`AP203` / `AP214` / `AP242`, с сохранением имён/цветов и слоёв из `BimMetadata`), `IGES`, нативный `BREP` OCCT.
  - **Сетки и веб-превью:** `STL` (ASCII/binary), `OBJ`, `glTF 2.0 / GLB` (с материалами и метаданными для просмотра в браузере и AR).
  - Интеграция с CLI (`geometry-export --approve`), MCP (`geometry_export_proposal`) и WPF («Экспорт 3D…»).
- **Точная синхронизация `OCCT ↔ nanoCAD`:** передача не-прямоугольных тел (`Loft`, `Sweep`, `Fillet`, булевы над цилиндрами) через временный `STEP`/буфер или нативные `Teigha`-команды в `Solid3d` с сохранением `Handle` + `Xrecord`, единой отменой **`1× Ctrl+Z`** и проверкой погрешности объёма до/после импорта.
- **`NVP Player`:** облегчённый режим запуска графа без канвы узлов — автоматически построенная форма из `NumberSlider`, `IntegerSlider`, `Toggle`, `LayerPicker`, `Dropdown` + кнопка «Запустить / Экспорт / Синхронизация» + предпросмотр 3D.
- **Связанное хранение в DWG:** запись ссылки и версии/хэша графа `.nvp` в `NamedObjectsDictionary` чертежа (кнопка «Открыть связанный граф»).
- **Нативная лента `.cuix`:** замена динамического вызова `mt.dll` в `NVPRIBBON` на штатный файл `.cuix` внутри `bundle/NanoCadVisualProgramming.bundle`, чтобы кнопка запуска NVP работала на всех поддерживаемых редакциях nanoCAD.

---

### `v2.8` · Скриптовые узлы и генеративная оптимизация

- **Безопасный Script Node (C# / опц. Python):** исполнение циклов, функций и рекурсии над `IGeometryKernel` в жёсткой песочнице (без `System.IO`, сети, `Process`, опасной рефлексии; лимиты времени, памяти и числа операций, отдельный `AssemblyLoadContext` / worker).
- **Генеративные исследования (`Parameter Sweep`):** сетки параметров, `Latin Hypercube`, многокритериальная оптимизация (аналог **Galapagos / Generative Design**: минимизация массы/коллизий при соблюдении ограничений габарита и бюджета), сохранение таблицы решений `CSV`/`XLSX`.
- **Новые инструменты MCP и замкнутый визуальный цикл для ИИ:**
  - `graph_sweep` (пакетный прогон параметров в рамках лимитов),
  - `graph_diagnose_fix` (структурированный отчёт об ошибке ядра/типа + безопасный патч-предложение),
  - `elicitation` (уточнение недостающих ограничений/материалов у человека),
  - прикрепление отрендеренного затенённого PNG (`image`) к `graph_preview` для визуальной самопроверки агентом.

---

### `v3.0` · Промышленный релиз, `IFC 4.3`, плагин `C3D` и экосистема

- **Платформа:** оценка и (при выгоде по памяти/SIMD/NuGet и совместимости с nanoCAD SDK) переход на **`.NET 8 LTS`**.
- **Коммерческий слой и BIM:**
  - доводка и живая проверка [Graph.NanoCad.Bim](../src/Graph.NanoCad.Bim/BimAdapterCommands.cs) на коммерческом nanoCAD BIM/Конструкции/Инженерия;
  - автономный экспорт/импорт **`IFC 4` / `IFC 4.3`** (`IfcProject` → `IfcSite` → `IfcBuilding` → `IfcStorey`, `PropertySets`, точная B-Rep/Tessellated геометрия, базовые проверки **IDS**);
  - пилот коммерческого подключаемого бэкенда **`Graph.Geometry.C3D`** (отдельный пакет, не требуемый для базового open-source режима).
- **Встроенный UI внутри nanoCAD:** опциональная док-панель `PaletteSet` (либо единое бесшовное окно с привязкой к главному окну nanoCAD).
- **Экосистема пакетов:** подписанный HTTPS-реестр (подпись манифеста + SHA-256 + политика доверенных ключей), документация по разработке пользовательских узлов с `IGeometryKernel`.
- **Надёжность и поставка:** стресс-бенчмарки `1000+` B-Rep тел (`volume`, `boolean`, `tessellation`, память native heap, восстановление worker'а), полный регресс-прогон и выпуск **`nvp-3.0.0-win-x64.zip`**.

---

## 5. Лицензирование, безопасность, совместимость и производительность

| Аспект | Требование / гарантия |
| --- | --- |
| **LGPL-2.1 (OpenCASCADE)** | Все DLL OCCT и `nvp_occt_bridge.dll` поставляются динамически как отдельные файлы; в архив включены лицензия, уведомления и инструкция по замене библиотек |
| **Граница AI/MCP (L0–L4)** | Без изменений: `McpAgent` не получает доступа к `cad/live_sync`; запись `STEP`/`IGES`/`IFC`/`glTF`/`XLSX` на диск проходит через **L2-подтверждение** (`allowedRoots` + явное согласие пользователя); `Graph.Core` и Script Node лишены I/O и сети |
| **Устойчивость нативной памяти** | Каждое тело отслеживается `SafeHandle` + счётчиком живых native-объектов; в автотестах проверяется отсутствие роста памяти после `1000` циклов `create → boolean → dispose` |
| **Обратная совместимость** | Графы `JSON v1` и проекты `.nvp` из `v1.0`–`v2.0` открываются без изменений; новые узлы, `Data Trees`, единицы и настройки ядра добавляются опциональными полями с миграцией в `Graph.Cli migrate` |
| **Лёгкий режим (`Basic`)** | Пользователи без нативного пакета `OCCT` (или CI на Linux/малых контейнерах) продолжают работать с `94+` базовыми узлами на `Graph.Geometry.Basic` |

---

## 6. Ключевые технические риски и способы снижения

| Риск | Влияние | Способ снижения |
| --- | --- | --- |
| Аварийное завершение (`segfault`) или зависание C++ ядра OCCT | Закрытие редактора WPF или хоста nanoCAD | Изоляция в `Graph.Geometry.Worker` (out-of-process), watchdog-таймаут, автоматический перезапуск и отнесение ошибки к конкретному узлу |
| Несовпадение допусков при обмене `OCCT ↔ ACIS/Teigha (nanoCAD)` | Потеря твёрдотельности (открытые оболочки), расхождение объёмов | Единая политика единиц/допусков, проверка `CheckValidity` и дельты объёма после round-trip `STEP`/`DWG`, задел под `Graph.Geometry.C3D` |
| Сборка C++/OCCT в среде без локального `.NET SDK` | Блокировка локального цикла разработки | Версионированный предсобранный `nvp_occt_bridge.dll` + CMake-пайплайн в GitHub Actions CI; локальный `build-local.ps1` продолжает собирать чистый C# |
| Взрыв потребления RAM и тесселяции на `1 000–10 000` тел | Тормоза вьюпорта и OutOfMemory | Адаптивный `linearDeflection`, инстансинг одинаковых тел (сетка колонн!), кэш мешей, лимит `MaxTriangles` и `LOD` при вращении камеры |
| Рост размера дистрибутива (`OCCT` добавляет десятки МБ) | Тяжёлый базовый архив | Разделение поставки: компактный `nvp-core` (`~1–5 МБ`) и отдельный подключаемый пакет `nvp-geometry-occt` (по аналогии с `Graph.NanoCad.Bim.dll`) |
| Ограничения `.NET 6` (окончание поддержки) | Проблемы с новыми пакетами SharpDX/MCP/C++ | Запланированная оценка миграции на `.NET 8 LTS` при сохранении обратной совместимости с nanoCAD SDK |
| Ограничения некоммерческого nanoCAD 26 (`mt.dll`, нет `BIM_ACCESS`) | Невозможность проверить коммерческий BIM и ленту API | Нативный `.cuix` в `.bundle`; строгая изоляция коммерческих API в `Graph.NanoCad.Bim` и явная матрица проверено/не проверено |

---

## 7. Критерии приёмки `v3.0` и первый практический шаг

### Измеримые критерии приёмки релиза `3.0.0`

| № | Проверка | Целевой критерий |
| --- | --- | --- |
| 1 | **Автономность (Dynamo Sandbox)** | Запуск `Graph.Editor.Wpf` и `Graph.Cli` на чистой машине **без nanoCAD**: создание точной 3D-модели, булевы, затенённый вьюпорт, экспорт `STEP` и `GLB` |
| 2 | **Математическая точность B-Rep** | Объём и площадь сферы, цилиндра, тора, полой колонны (`Box - Cylinder`) и `Loft` двух кругов совпадают с аналитическими формулами в пределах **`1e-4%`** |
| 3 | **Надёжный `Loft` / `Sweep` / `Fillet`** | Построение не-прямоугольного перехода и трубы по 3D-сплайну, проверка `IsValid=True`, `IsClosed=True`, круговой экспорт/импорт `STEP AP242` и синхронизация в nanoCAD `Solid3d` (`1× Ctrl+Z`, `0` дублей) |
| 4 | **Изоляция сбоев** | Принудительное завершение процесса `Graph.Geometry.Worker` во время расчёта не закрывает WPF/nanoCAD; следующий пересчёт автоматически поднимает новый воркер |
| 5 | **Производительность и утечки** | `1000` инстансов/тел во вьюпорте с плавной орбитой; рост native heap после `1000` циклов `create → boolean → dispose` — отсутствует / стабилизируется |
| 6 | **Паритет MCP и безопасность** | Все узлы `v1.4`–`v2.5` доступны в MCP; PNG-превью и `resources/subscribe` работают; `McpAgent` заблокирован в `cad/live_sync`; запись файлов ограничена L2 |
| 7 | **Регрессия** | Все **`215/215`** существующих проверок `v2.0.0` проходят без изменений; старые проекты `.nvp` и `JSON v1` открываются и вычисляются |

### Рекомендуемый первый шаг
1. **Запустить этап `v2.1`** (чистый C# без риска нативных сборок): закрыть 4 пробела в [McpServer.cs](../src/Graph.Mcp.Server/McpServer.cs) и добавить `Vector3`/`Matrix4x4`/`Plane`/`CoordinateSystem`/`UnitSystem` в `Graph.Core`.
2. **Параллельно выполнить короткий spike `OCCT`:** собрать минимальный `nvp_occt_bridge.dll` (CMake, Windows x64) с 4 функциями (`make_box`, `make_cylinder`, `boolean_subtract`, `export_step`/`tessellate`), проверить точный объём `Box − Cylinder` и размер итогового архива перед началом `v2.2`.
