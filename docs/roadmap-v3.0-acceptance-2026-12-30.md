# Приёмка дорожной карты v2.1 → v3.0 (изолированная ветка)

База: `7a948a9b5d7d73033c93164123ae44251dac1f45`, исходный [план](roadmap-v3.0.md) сохранён без изменения. Эта ветка — реализация автономного геометрического фундамента и существенной части каждого этапа, **не выпущенный и не полностью принятый v3.0**. Состояние Windows/nanoCAD, коммерческие SDK и полный промышленный архив не подтверждены. Не следует менять номер поставки на 3.0.0 до закрытия этих ворот.

## Сводка реализации и оставшихся ворот

| Этап | Реализовано | Остаток / критерий выпуска |
| --- | --- | --- |
| v2.1 | Схемы и команды MCP для контролов, lacing, input levels, Freeze, отчёт/кэш, Таблицы/Пакеты, PNG, HTTP/SSE, advisory roots/list; 18 математических узлов, double, аффинные преобразования/единицы | Реальные CAD named-pipe события и scoped подписки в Windows; нельзя выдавать approximated геометрию за точную. |
| v2.2 | `IGeometryKernel`, неизменяемые recipes, Basic/OCCT, native C ABI и SafeHandle; изолированный worker, бюджет/timeout/отмена/рестарт, реальная нативная геометрия; host boolean/Loft/Sweep adapter без AABB-подмены | Windows DLL/NamedPipe и реальный nanoCAD SDK + живая Loft/Sweep, Handle/Undo; host API зависит от редакции. Не выдавать рабочую Linux сборку за Windows. |
| v2.3 | 37 узлов аналитических/рациональных NURBS-кривых, длина, производные, касательные, кривизна, точные поддержанные пересечения и операции, явная дискретизация | Общие NURBS-конусные пересечения/офсеты, гарантированное глобальное closest для произвольной кривой, минимальное кручение, общий trim/extend/сложные fillet. |
| v2.4 | 15 поверхностных узлов: точная тензорная NURBS, рациональный revolve, линейчатый loft/экструзия/straight sweep, UV/iso/curvature, quad/tri, явная сетка; 8 mesh-узлов (топология, signed volume, Delaunay/Voronoi, smooth/decimate), 10 Data Tree узлов | Trim/offset/thicken произвольных NURBS, произвольный curved sweep, Voronoi на поверхности, mesh-булевы, точное CAD-представление сложных поверхностей. |
| v2.5 | 16 B-Rep recipe nodes, примитивы, точные OCCT Boolean, круговой/полигональный loft/sweep, all-edge fillet/chamfer, validity, масса/инерция/границы, точные distance/clash | Shell, split, draft, edge-selective operations и стабильная топология Face/Edge/Vertex, направляющие loft, произвольный 3D NURBS-spine. |
| v2.6 | Shaded WPF Viewport3D с native worker и managed mesh, selective preview, камера, секущие плоскости без caps, picking, Freeze, Relay, heatmap, graph diff, безопасное отдельное редактирование подграфа, переносимость Preview Tests | Живой WPF UX, 60 FPS на 1000 тел, постоянные топологические идентификаторы и двусторонняя DWG selection, полноценное in-place редактирование. |
| v2.7 | Реальный автономный STEP AP242/BREP/IGES roundtrip, STL/OBJ/GLB (mesh), L2 CLI/export proposal, NVP Player с типизированными параметрами; визуализация и private run | STEP AP203/AP214 + цвета/слои/имена/XDE, точное DWG B-Rep roundtrip, `1× Ctrl+Z`, `0` дублей в живом хосте, связанный NOD, `.cuix` и PaletteSet. |
| v2.8 | Безопасный ограниченный DSL ScriptMap (не C#/Python), grid/Latin Hypercube + Pareto/diagnose, CLI и MCP, JSON/CSV/XLSX по разрешению; точные native PNG | Песочница произвольного C#/Python **не реализована**; требуется доказуемая изоляция процесса/OS, а не AssemblyLoadContext. Native mass objective sweep, полноценная оптимизация и elicitation остаются отдельной задачей. |
| v3.0 | IFC4/IFC4X3_ADD2 tessellation экспорт и строго ограниченный импорт proxy subset + IDS 1.0 scalar/entity checks; подписанный манифест/стадирование/доверенные ключи/проверка HTTPS index; native stress; исправлен реальный SDK build (старое `.sln` не имело конфигураций сборки) | Арбитрарный IFC/exact IFC B-Rep, промышленная IDS, опубликованный HTTPS-реестр, C3D SDK/лицензия, коммерческое BIM, подписанные Windows native/host пакеты, полный Windows regression, архив 3.0.0. |

## Точность и безопасность

В графе `GeometryRecipe` — только чистый неизменяемый рецепт. Он не является B-Rep до вычисления выбранным ядром. `GeometryFidelity` явно разделяет analytic/approximate/exact native; ввод, состоящий из ранее дискретизированных профилей, остаётся approximate даже при материализации валидного B-Rep. Core не загружает native DLL. Кэш не хранит указатели; после отказа worker рецепт остаётся воспроизводимым. Операции native не смешивают kernel/allocation state с UI, в worker попадёт байтовый результат, а L2 запись выполняет только host после проверки пути/Approve. Новые exact и direct mesh выходы не могут быть незаметно отброшены в legacy CAD sync; Freeze также блокирует частичные планы/экспорт. NamedPipe/host capability требуется проверять на настоящем Windows.

## Платформа .NET

По [политике Microsoft](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) на 30.12.2026 поддержка .NET 6 завершена 12.11.2024, а .NET 8 — 10.11.2026. Поэтому переход 6 → 8 не даёт поддерживаемый production runtime. Рекомендуемая следующая цель автономного Desktop/CLI/MCP/Worker — .NET 10 LTS (поддержка до 14.11.2028); host должен сохранять совместимость с фактически загружаемым runtime SDK nanoCAD 26. Проверочный SDK 10.0.405, runtime 10.0.16, архив sha512 сверён по release metadata. На отдельной копии итогового управляемого кода со сменой TargetFramework для автономного слоя на `net10.0` реально собраны Core/Editing/CLI (включая новые worker/native managed wrappers): **51/51 + 30/30 + 10/10 = 91/91**, 0 предупреждений и ошибок. Это оценка переносимости, не смена target/не доказательство совместимости SDK или runtime Windows/nanoCAD. Для 3.0 необходима отдельная dual-target/IPC миграция и проверка на Windows.

## Практический запуск (Linux/macOS команды адаптируются, основной UI — Windows)

Соберите C# SDK projects на машине с .NET 6 SDK (существующий compatibility target) и установленными SDK ссылками для хостовой сборки. Для автономной геометрии установите отдельную shared OCCT 7.8+ и соберите мост по [нативной инструкции](../native/nvp_occt_bridge/README.md). На Windows загрузка `Graph.NanoCad` и `Graph.NanoCad.Bim` требует собственного SDK: они намеренно исключены из standalone SDK-build, но остаются в `.sln` и собираются явно.

```powershell
# Windows, не требует nanoCAD для управляемого standalone build.
pwsh -File tools/build-sdk.ps1 -OutDir artifacts/sdk
# Должен быть фактически собранный нативный x64 модуль.
$native = 'C:\sdk\nvp-geometry-occt\bin\win-x64\nvp_occt_bridge.dll'
dotnet artifacts/sdk/Graph.Cli.dll geometry-evaluate examples/3d/exact-box-cylinder.json --native $native
# Ожидаемый объём 1000 - 40π = 874.336293856408 мм³.
dotnet artifacts/sdk/Graph.Cli.dll geometry-export examples/3d/exact-box-cylinder.json --native $native --out artifacts/cut.step --root artifacts --approve
dotnet artifacts/sdk/Graph.Cli.dll geometry-import artifacts/cut.step --native $native
dotnet artifacts/sdk/Graph.Cli.dll geometry-export examples/3d/exact-box-cylinder.json --native $native --out artifacts/cut.ifc --root artifacts --approve
dotnet artifacts/sdk/Graph.Cli.dll geometry-import artifacts/cut.ifc
# Отдельная проверка IDS: --ids path/to/check.ids
# MCP exact mode, server-controlled paths (не аргументы инструмента):
dotnet artifacts/sdk/Graph.Mcp.Server.dll --root examples --geometry-worker artifacts/sdk/Graph.Geometry.Worker.dll --geometry-native $native
# Shaded standalone editor:
dotnet artifacts/sdk/Graph.Editor.Wpf.dll examples/3d/exact-box-cylinder.json --geometry-worker artifacts/sdk/Graph.Geometry.Worker.dll --geometry-library $native
# Human-approved named output, без изменения исходного графа:
dotnet artifacts/sdk/Graph.Cli.dll graph-sweep examples/truss.json --request examples/sweep-truss-request.json
```

Форматы STEP/BREP/IGES требуют точный kernel. IFC/GLB/STL/OBJ — явно tessellated. Для approximate source требуется отдельное `--allow-approximate`; новые файлы не перезаписываются. IFC проверка действует только в описанном [подмножестве](ifc-tessellated-import.md).

## Проверки и статус выпуска

См. итоговые результаты интегрированной сборки и тестов ниже. Дополнительные отчёты: [ядро](geometry-kernel.md), [деревья/оптимизация/доверие](data-tree-sweep-trust.md), [Freeze](freeze-semantics.md), [IFC import](ifc-tessellated-import.md). Не выполнять `NETLOAD` новой непроверенной DLL в действующем DWG; первая живая проверка должна идти на новой копии чертежа с контролем Handle, Undo, объёмов и ошибок. Не публиковать неподтверждённый архив или повышать версию, а новые hosted GitHub Actions не запускались.

### Интегрированный прогон (30.12.2026)

- Реальная SDK сборка решения .NET 6.0.428, Release: **23 управляемых проекта** (включая 13 test assemblies), **0 предупреждений, 0 ошибок**. WPF и Windows test DLL кросс-собраны с официальным WindowsDesktop reference pack; SDK-only native host проекты намеренно не входят в standalone сборку. В исходном `.sln` отсутствовал ProjectConfigurationPlatforms, из-за чего сборка могла завершиться успешным статусом без единой DLL. Теперь от CLI/CI обязательно проверяется наличие требуемых файлов.
- `Graph.Tests` **51/51**, `Graph.Editing.Tests` **30/30**, `Graph.Cli.Tests` **10/10**, `Graph.Preview.Tests` **10/10**, `Graph.Geometry.Tests` **55/55** с фактической OCCT 7.8.1 и отдельным worker. Это 156 успешных проверок пяти полных доступных наборов. Core проверяет каталог **200** встроенных узлов (94 исходных + 106 новых).
- `Graph.Mcp.Server.Tests`: **28 успешных** проверок реального stdio, HTTP, SSE, roots, native worker и export proposals, затем остановка в существующем CAD named-pipe сценарии. `Graph.CadBridge.Tests` также не смог открыть named pipe; минимальный независимый `socket(AF_UNIX, SOCK_STREAM)` в среде запрещён (EPERM), и исходная база 2.0.0 воспроизводит проблему. Эти два набора **не зелёные**, их необходимо повторить на Windows. 6 WindowsDesktop тестовых наборов собраны, но не выполнены на Linux. Никакой результат 215/215 по новому дереву не заявлен.
- Реальная fallback-сборка без SDK на PowerShell 7.6.9 (Roslyn/C#10, ссылки на runtime .NET6), `tools/build-local.ps1 -Mcp -Release` успешно собрала headless компоненты и расширение, повторно **51/51 Core, 30/30 Editing, 10/10 CLI, 10/10 portable Preview**. В процессе найден и устранён nullable defect `HttpListenerRequest.HttpMethod`: Roslyn Release трактовал предупреждение как ошибку. Fallback `-Editor` с WindowsDesktop Runtime и `-SdkZip` не выполнялся на Linux.
- Реальный CLI на новом графе `Solid.Box → Solid.Subtract ← Solid.Cylinder`: 874.336293856408 мм³; реальный экспорт STEP/BREP/IGES и обратное чтение 874.3362938564036 / 874.3362938564078 / 874.336293856408 мм³. GLB (magic `glTF`), STL, OBJ, IFC реально записаны с авторизацией L2 в одноразовый каталог. IFC4.3 тела с вырезом: **268 треугольников**, замкнутая сетка, независимый IfcOpenShell 0.9.0.post1 EXPRESS-валидатор **0 замечаний**, standalone импорт того же файла вернул 268 треугольников. IFC4 и IFC4.3 отдельного ящика по unit `cm`, 12 треугольников, 8 вершин, габариты 20×30×40 мм, обе проверки EXPRESS без замечаний. Native clash: объём пересечения 125.6637061435917 мм³, расстояние 0. Реальный CLI sweep: 3 варианта, Pareto index 0, XLSX создан после --approve.
- Native C ABI: CMake/CTest **3/3** (включая 1000 deterministic create/boolean/dispose циклов и Unicode STEP/BREP/IGES). Registry count = 0 после каждого цикла; RSS 26912 → 26944 → 26952 KiB на измерениях. Это стабилизация для наблюдённого сценария, а не доказательство отсутствия всех возможных утечек. Managed tests реально прервали worker во время 35 операций, отмена/timeout и повторный запуск подтверждены. Не публиковали бинарники OCCT и не запускали hosted CI.

**Решение:** готово к проверке экспериментальной ветки; промышленный релиз v3.0 и слияние без дополнительного согласования не рекомендованы до проверки remaining gates. Ни одна операция не выполнялась на рабочем DWG.
