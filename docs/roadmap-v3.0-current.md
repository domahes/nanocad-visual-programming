# Актуальная дорожная карта: `9d8cc28` → `v3.0.0`

Документ фиксирует проверенное состояние проекта на коммите **`9d8cc28`** (30.12.2026) и задаёт конкретный путь до промышленного релиза **`3.0.0`**. Исходный план [roadmap-v3.0.md](roadmap-v3.0.md) и промежуточный отчёт [roadmap-v3.0-acceptance-2026-12-30.md](roadmap-v3.0-acceptance-2026-12-30.md) сохранены без изменений.

---

## 1. Подтверждённая база (`9d8cc28`, Windows x64)

| Слой | Подтверждённое состояние |
| --- | --- |
| **Ядро и узлы** | `200` встроенных узлов (`2D`, `3D`, `BIM`, контролы, `CodeBlock`, `Lacing`/`List@Level`, Data Trees, 3D-математика, аналитические и NURBS-кривые/поверхности, сетки, `GeometryRecipe`, `Freeze`, `Relay`, `ScriptMap`, `Sweep`), инкрементальный пересчёт (`10 800` объектов за `2–4 мс`). |
| **Автономное 3D-ядро** | Собран и проверен Windows x64 `nvp_occt_bridge.dll` (`OCCT 7.9.3`, MSYS2 `CLANG64`, `Clang 23.1.8`, `193 024` байт), изолированный `NamedPipe`-воркер (`Graph.Geometry.Worker`), **`55/55`** `Graph.Geometry.Tests`, **`30/30`** `Graph.Mcp.Server.Tests` (без `SKIP`), `CLI` roundtrip `STEP`/`BREP`/`IGES`/`GLB`/`STL`/`OBJ`/`IFC4X3_ADD2` (отн. ошибка объёма `2.6e-16`). |
| **nanoCAD 26 (живой прогон)** | **25/25 DLL** (`Release`, `0` предупреждений), **13/13** наборов (**275** проверок PASS), живой **nanoCAD `26.0.7714.4962`**: `NVPDIAG3D` `10/10`, `Live Sync` (`SYNC2`: `unchanged=1, updated=1, 0` конфликтов после `DEF-004`), реальные `Loft`/`Sweep`/`Subtract` `Solid3d` с точными объёмами (`1040`, `466.274`, `2160 мм³`), `1× Ctrl+Z`, `McpAgent` заблокирован (`live_sync_forbidden`). |
| **Открытые хвосты перед `v3.0.0`** | (1) GitHub CI падал на `12/13` (`FindRepoRoot()` останавливался в `artifacts/ci` из-за скопированного `examples/truss.json`); (2) локальный бандл MSYS2 OCCT тянет `139` DLL / `~201 МиБ` (нужна компактная MSVC `novtk` сборка); (3) замечание `BREP after STEP` в `utf8_exchange.py` под Python 3.15; (4) `.NET 6` в статусе EOL. |

---

## 2. Сводный план до `v3.0.0`

| Этап | Версия | Приоритет | Зависимости | Ключевая цель | Измеримый критерий приёмки |
| --- | --- | :---: | --- | --- | --- |
| **1** | `v2.9-rc1` | **P0** | `9d8cc28` | Зелёный Windows CI (`13/13`) + компактная MSVC `occt novtk` сборка и упаковщик бандла | CI `build-and-test` **13/13 PASS**; `native-occt-win-x64` собирает `nvp_occt_bridge.dll` (`PREFIX ""`), прогоняет `CTest`, собирает `nvp-geometry-occt-win-x64` с `manifest.json`/LGPL-2.1 и проходит `Graph.Geometry.Tests` (`55/55`) + `Graph.Mcp.Server.Tests` (`30/30`) с чистым `PATH` |
| **2** | `v2.9-rc2` | **P0** | `v2.9-rc1` | Топология `Face`/`Edge`/`Vertex`, `Shell`/`Split`/`Draft` и сквозной NURBS в OCCT | Выборочные `FilletEdges`/`ChamferEdges`, `Shell`, `SplitByPlane`/`SplitBySolid`, многопрофильный `Loft` с рельсами, `Sweep` по 3D NURBS, точные `NURBS`-пересечения и `Trim`/`Offset`/`Thicken` |
| **3** | `v2.9-rc3` | **P0** | `v2.9-rc2` | Бесшовный B-Rep `OCCT ↔ nanoCAD`, `.cuix` и `PaletteSet` | Передача произвольного OCCT-тела (с фасками/`Shell`) в `Solid3d` nanoCAD с `Handle` + `Xrecord` + `LiveSnapshotHash` + `1× Ctrl+Z` и дельтой объёма `< 1e-4%`; штатная лента `.cuix` без `mt.dll` fallback; ссылка на `.nvp` в `NOD`; `STEP` XDE (слои/цвета) |
| **4** | `v2.9-rc4` | **P1** | `v2.9-rc2` | GPU 3D-вьюпорт (DirectX 11) и UX уровня Grasshopper | `60 FPS` на `1000+` телах с инстансингом; секущие плоскости с заглушками (caps); пикинг граней/рёбер `3D ↔ узел ↔ DWG`; `in-place` редактирование подграфов; виджеты `Graph Mapper`, `Value List`, `Color Swatch`, `Panel` |
| **5** | `v2.9-rc5` | **P1** | `v2.9-rc2`, `v2.9-rc3` | OS-песочница C#/Python Script Node и генеративная оптимизация | Скриптовый узел в изолированном процессе без I/O/сети с API `IGeometryKernel`; оптимизатор (эволюционный/Парето) по нативным OCCT-массам и `ClashDetect` + галерея вариантов; MCP `elicitation` и scoped `resources/subscribe` на `cad/events` |
| **6** | `v3.0-beta` | **P0** | `v2.9-rc1`–`rc5` | Переезд на `.NET 10 LTS`, полный `IFC 4.3` и коммерческий BIM/`C3D` | Автономный слой (`Core`/`Cli`/`Mcp`/`Worker`/`Editor`) на **`.NET 10 LTS`** при сохранённой совместимости хоста nanoCAD 26; классы `IfcWall`/`IfcColumn`/`IfcBeam` + `ExtrudedAreaSolid`/B-Rep + `IDS 1.0`; живая проверка `Graph.NanoCad.Bim` и пилот `Graph.Geometry.C3D` |
| **7** | `v3.0.0` | **P0** | `v3.0-beta` | Промышленный релиз и экосистема пакетов | Публичный подписанный HTTPS-реестр + стартовые пакеты; стресс-тест `1000+` B-Rep тел без утечек памяти; полный регресс Windows + nanoCAD 26; подписанные архивы `nvp-3.0.0-win-x64.zip` и `nvp-geometry-occt-win-x64.zip` |

---

## 3. Неизменяемые инварианты

1. **Чистота `Graph.Core`:** без файлового I/O, сети, WPF, nanoCAD и прямых вызовов native DLL.
2. **Барьер L0–L4:** `McpAgent` никогда не получает `cad/live_sync`; файловый экспорт (`STEP`/`IGES`/`BREP`/`GLB`/`IFC`/`XLSX`) всегда требует **L2-подтверждения**.
3. **Изоляция сбоев:** нативные вычисления по умолчанию выполняются в отдельном процессе `Graph.Geometry.Worker` (сбой C++ не закрывает редактор и САПР).
4. **Обратная совместимость:** все графы `JSON v1` и проекты `.nvp` из `1.0`–`2.0` продолжают открываться и вычисляться без потерь.
5. **LGPL-2.1 (OCCT):** только динамическая линковка, отдельные заменяемые DLL, лицензии и `manifest.json` с SHA-256 в каждом пакете `nvp-geometry-occt`.

---

## 4. Текущий статус

- **Этап 1 (`v2.9-rc1`) — в работе:** исправление `FindRepoRoot` в `Graph.Reliability.Tests`, `PREFIX ""` на Windows в `CMakeLists.txt`, `os.add_dll_directory` в `utf8_exchange.py`, упаковщик `tools/package-occt-bundle.ps1` и job `native-occt-win-x64` (`MSVC 2022` + `conda-forge occt=7.8.1 novtk`) в `.github/workflows/ci.yml`.
