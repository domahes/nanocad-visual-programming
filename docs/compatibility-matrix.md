# Матрица совместимости `2.0.0`

Проверки относятся к локальному комплекту Windows x64 `2.0.0` (этапы `v1.1`–`v2.0`). Финальная живая приёмка `1.0.0` (`R01`–`R04`) сохранена в [отчёте](skydive-v1.0.md) · [результатах](../artifacts/skydive-v10/report-v1.0.0.md). Бенчмарки масштабирования `2.0.0` — в [v2.0-benchmarks.md](v2.0-benchmarks.md).

| Компонент | Конфигурация | Статус |
| --- | --- | --- |
| Сборка из исходников | Windows x64, PowerShell 7.6.9 и его Roslyn, .NET 6.0.11 | Проверены сборка Release с предупреждениями как ошибками, 11 автономных наборов и запуск из папки поставки |
| CLI и MCP | `Microsoft.NETCore.App 6.0.11` x64 | Проверены расчёт, экспорт SVG, миграция, локальные `stdio` и Streamable HTTP |
| Редактор WPF | `Microsoft.WindowsDesktop.App 6.0.11` x64 | Проверены вычисления, проекты NVP, рендеринг, ручные узлы и расширения в автономных проверках |
| Плагин nanoCAD 1.0.0 | SDK `NC_SDK_RU_26.0.7714.4962.8915.zip`, x64 | DLL собрана по SDK. Живая приёмка `R01`–`R04` пройдена (`4/4 PASS`) |
| nanoCAD 26 `26.0.7714.4962` | Отдельный процесс некоммерческой редакции | Подтверждены `NETLOAD`, `NVPDIAG3D` (9/9 проб OK), `NVPSYNC` 2D с `1× Ctrl+Z`, MCP HTTP + `NVPAPPLY` 3D/BIM (с дедупликацией `requestId`), `NVPTESTROLLBACK`, `NVPPREVIEW`/`NVPCLEAR` (`DBMOD` без изменений) |
| MSBuild | Проекты `.csproj` для .NET 6 | Полного SDK в текущей среде нет. Этот путь сборки не проверен |
| Другие версии nanoCAD, коммерческий BIM/IFC | — | Некоммерческая платформа 26.0.7714.4962 проверена с `Graph.NanoCad.Bim.dll` (`NVPBIMDIAG`: `MULTICAD=AVAILABLE (mapimgd)`, `BIM_ACCESS=UNAVAILABLE`, `IFC_TYPE=UNAVAILABLE`); коммерческий BIM/Конструкции/Инженерия не проверены |

## Дополнения `v1.6` (инженерная библиотека, таблицы и BIM-адаптер)

| Компонент | Конфигурация | Статус |
| --- | --- | --- |
| Объекты DWG `v1.6` | `Spline`, `Arc3D`, `SolidOp3D` (`Union`/`Subtract`/`Intersect`/`Loft`/`Sweep`), `Text` (`DBText`), `MText`, `DimensionAligned`, `Hatch` (`ANSI31`), `BlockInsert` (с атрибутами) | Живой прогон в nanoCAD `26.0.7714.4962` (`PID = 36592`): `created=7, uniqueHandles=7`, `1× Ctrl+Z` подтверждён |
| Обмен таблицами | `CSV` (RFC-4180), `JSON` (`{columns, rows}`), OpenXML `XLSX` (`TableExchange` и CLI `table-export`/`table-import`) | Круговой тест `CSV`/`JSON`/`XLSX` OK; политика L2 (отказ без `--approve` / вне `allowedRoots`) подтверждена |
| Опциональный адаптер `Graph.NanoCad.Bim.dll` | Отдельная x64-сборка (`mapimgd.dll`, `mapibasetypes.dll`, `imapimgd.dll`), не влияет на `Graph.NanoCad.dll` | `NETLOAD` + `NVPBIMDIAG` OK: `7` сборок (`hostAecBaseMgd`, `hostAeccDbMgd`, `hostAecExtMgd`, `mapimgd`, `McBimUI`), `MULTICAD=AVAILABLE (mapimgd)`, `BIM_ACCESS=UNAVAILABLE`, `IFC_TYPE=UNAVAILABLE`, `nvpBim=2` после синхронизации |

## Дополнения `v2.0` (встроенный хостинг, пакеты, масштаб и CI)

| Компонент | Конфигурация | Статус |
| --- | --- | --- |
| Автозагрузка `.bundle` | `bundle/NanoCadVisualProgramming.bundle/PackageContents.xml` + `tools/install-bundle.ps1` | Проверена установка структуры `PackageContents.xml` + `Contents/` (`BUNDLE_OK=True`) |
| Встроенный хостинг `IExtensionApplication` | `NVPEDITOR` (автозапуск `CadReadBridge` + `Graph.Editor.Wpf --live-cad`) и `NVPRIBBON` | Живой прогон в nanoCAD `26.0.7714.4962` (`PID = 11744`): `NVPEDITOR\|OK`, `AUTO_BRIDGE_PING` OK; `NVPRIBBON\|FALLBACK` (безопасный отказ без падения при `mt.dll`) |
| Менеджер пакетов `nvp-package.json` | `PackageManifest`, `PackageRepository`, CLI `packages`, диалог «Пакеты» в WPF | Полный цикл `install`/`list`/`verify`/`disable`/`enable`/`uninstall` с реальным SHA-256 (`PACKAGES_OK=True`) |
| Масштабирование и инкрементальный пересчёт | `10 800` объектов (`76` узлов, `4` пересчитано / `72` кэш, `8.92 мс`) | Подтверждено `Graph.Reliability.Tests` (`9/9 PASS`) |
| MSBuild `.sln` и CI | `NanoCadVisualProgramming.sln`, `.github/workflows/ci.yml` | Файлы созданы; сборка/тесты без локального .NET SDK не выполнялись в этой среде (используется `tools/build-local.ps1`) |

## Форматы данных

| Формат | Проверка |
| --- | --- |
| JSON графа v1 | Семь примеров 2D и 3D/BIM из репозитория, результаты в CLI, WPF, MCP и плане CAD |
| NVP v1 | Сценарии v0.2, v0.4, v0.7 и v0.8. Сохраняются координаты, связи, порядок выходов, типизированные параметры, фиксации ответов и BIM-данные |
| Черновики | Миграция сохраняет поддерживаемые черновики и выводит диагностику вычисления. Неизвестные версии и поля отклоняются |
| Подграфы и модули | `.nvpsub.json` v1, `IGraphNodeModule.ContractVersion = 1`. Для вычисления подключите использованные подграфы и доверенные DLL |
| DWG | `Handle` и метаданные `Xrecord`. В 1.0.0 подтверждены вживую синхронизация 2D (`NVPSYNC`), 3D/BIM (`NVPAPPLY` через MCP HTTP с дедупликацией), единая отмена (`1× Ctrl+Z`), откат транзакции (`NVPTESTROLLBACK`) и временное отображение (`NVPPREVIEW`/`NVPCLEAR`) |

## Совместимость MCP

| Клиент | Сервер и транспорт | Проверенный результат |
| --- | --- | --- |
| Независимый клиент JSON-RPC на C# | `Graph.Mcp.Server` по stdio | `initialize`, `tools/list`, `tools/call`, `resources/read`, `prompts/get`, ошибки аргументов, отказ чтения за пределами разрешённого каталога, отмена |
| Независимый `HttpClient` | `Graph.Mcp.Server` по Streamable HTTP на loopback | JSON и SSE, Bearer, `Origin`, `Mcp-Session-Id`, открытие и завершение сессии, чтение ресурсов и вызов инструментов |
| `McpStdioClient` | `Graph.Mcp.Server` по stdio | Обнаружение и вызов инструментов, разбор структурированных результатов |
| `McpStdioClient` и `ManualNodeRunner` | Независимый тестовый сервер PowerShell по stdio | Ответ `content`, проверка схемы, неправильный тип данных, тайм-аут, отмена и использование клиента после отмены |

На stdio проверено согласование дат протокола `2024-11-05`, `2025-03-26`, `2025-06-18`, `2025-11-25` и `2026-07-28`. На Streamable HTTP проверены последние четыре значения, начиная с `2025-03-26`. Сервер PowerShell согласует `2024-11-05`. Проверки фиксируют поведение реализации при таком согласовании и охватывают перечисленные операции. Сертификация всей спецификации и совместимость с конкретными сторонними продуктами остаются за пределами проверок.

Доступ по HTTP проверен на `127.0.0.1`. Отдельно проверены ограничения авторизации, источника, размера и конкурентности (`401`, `403`, `413`, `429`). Для внешнего развёртывания требуется отдельно проверить защиту канала и настройки доступа. Для записи в DWG требуется подтверждение в nanoCAD через `NVPAPPLY`.

[Результаты сборки и инструкция](release-v1.0.md) · [Ручная приёмка Skydive](skydive-v1.0.md)
