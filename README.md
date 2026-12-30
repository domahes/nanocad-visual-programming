# Узловой граф для nanoCAD 26

> **Разработка автономной геометрии v2.1–v3.0:** [дорожная карта](docs/roadmap-v3.0.md) · [приёмка и команды запуска](docs/roadmap-v3.0-acceptance-2026-12-30.md). Точное ядро OCCT устанавливается отдельно. Ветку нельзя считать промышленным релизом 3.0 без Windows/nanoCAD-проверок.

**1.0.0 · локальная поставка.** Редактор WPF, CLI и MCP работают с графами до **1024** узлов, JSON до **1 МиБ** и проектами NVP до **4 МиБ**. Доступны 56 встроенных узлов, подграфы, модули C#, 2D, 3D и BIM. Подключение к nanoCAD 26 поддерживает чтение, временную геометрию и синхронизацию объектов DWG.

## Запуск из комплекта 1.0.0

Распакуйте `nvp-1.0.0-win-x64.zip` и запустите `Start-Editor.cmd` из полученной папки. Нужен x64 .NET 6 Desktop Runtime. Для работы с чертежом загрузите `Graph.NanoCad.dll` из той же папки через `NETLOAD` в nanoCAD 26. Комплект прошёл **175/175** автономных проверок и живую приёмку **`R01`–`R04` (4/4 PASS)** в nanoCAD `26.0.7714.4962` ([отчёт](artifacts/skydive-v10/report-v1.0.0.md)).

Из папки комплекта выполните

```powershell
dotnet .\Graph.Cli.dll .\examples\truss.json
dotnet .\Graph.Cli.dll migrate .\examples\truss.json --check
dotnet .\Graph.Mcp.Server.dll --root .\examples
```

Консоль выводит три отрезка, сервер MCP принимает JSON-RPC по `stdio`. Подключая его в клиенте, задайте `dotnet` как программу, абсолютный путь к `Graph.Mcp.Server.dll` и пару аргументов `--root <каталог графов>`.

[Сборка, ZIP и контрольные суммы](docs/release-v1.0.md) · [Матрица совместимости](docs/compatibility-matrix.md) · [Финальная проверка Skydive](docs/skydive-v1.0.md)

### Миграция прежних проектов

```powershell
dotnet .\Graph.Cli.dll migrate .\example-old.nvp --check
dotnet .\Graph.Cli.dll migrate .\example-old.nvp --out .\example-normalized.nvp
```

`migrate` проверяет JSON графа v1 и NVP v1, сохраняет координаты карточек, связи и порядок выходов. Запуск без флагов показывает статус формата. `--check` возвращает `0` для актуального файла или `3`, если нужна нормализация. `--out` пишет отдельный новый файл того же формата. `1` означает ошибку данных или ввода-вывода, `2` — ошибку аргументов. Диагностика вычисления сохранённого черновика выводится отдельно. При использовании расширений передайте те же `--ext` и `--subgraphs`, что при обычном расчёте.

![Редактор WPF с графом фермы, библиотекой узлов, свойствами и проекцией](docs/editor.png)

В [примере фермы](examples/truss.json) узел `half` задаёт половину пролёта, `rise` — высоту. Узел `span` складывает `half` с самим собой. Из трёх точек получаются два ската и основание.

[Дорожная карта AI и MCP](ROADMAP.md) · [Архитектура и материалы SDK](docs/architecture.md) · [Проверка v0.4.2 через Skydive](docs/skydive-v0.4.2.md) · [Пример SVG из CLI](docs/truss.svg)

| Граф | Ожидаемый результат |
| --- | --- |
| [Треугольная ферма](examples/truss.json) | 3 отрезка, габариты 120 × 35 |
| [Секционная ферма](examples/parametric-truss.json) | 13 отрезков при `bays = 4`, 25 при `bays = 8` |
| [Сетка колонн](examples/column-grid.json) | 12 окружностей радиуса 250, шаг 6000 по обеим осям |
| [Радиальный массив](examples/radial-array.json) | 12 отрезков с шагом 30° |
| [Смешанная геометрия](examples/mixed-geometry.json) | Отрезок, окружность, четверть окружности и открытая полилиния. Общие габариты 70 × 30 |

## Редактор WPF

Откройте `Start-Editor.cmd` рядом с `Graph.Editor.Wpf.dll`. В заголовке окна указана версия `1.0`. Запуск из [tools/Start-Editor.cmd](tools/Start-Editor.cmd) использует сборку из `artifacts\local`. По умолчанию открывается ферма. Можно перетащить файл `.nvp` или `.json` на `Start-Editor.cmd`.

Для автономной сборки из корня репозитория нужны PowerShell 7.3+ с Roslyn и установленный x64 .NET 6 Desktop Runtime. Локальная проверка выполнена в PowerShell 7.6.9 с `Microsoft.WindowsDesktop.App 6.0.11`. Если текущая DLL занята, задайте новый каталог параметром `-OutDir` и используйте его во всех командах запуска и проверки.

```powershell
pwsh -File .\tools\build-local.ps1 -Editor -Mcp
dotnet .\artifacts\local\Graph.Editor.Wpf.dll .\examples\truss.json
```

### Первое изменение

1. Дважды щёлкните карточку `half`. Введите `80` в поле «Значение» справа и нажмите Enter. Аналогично задайте `rise = 50`. Проекция обновляется во время ввода. Esc возвращает прежнее значение.
2. Убедитесь, что ширина стала 160, высота 50, а точка `top` имеет координаты (80, 50). При `half = 0` редактор подсветит ошибку `base` и отключит экспорт. Верните корректное значение через Ctrl+Z.
3. **Сохранить** создаёт рабочий проект `.nvp` с координатами карточек. Сохранять можно и черновики с неподключёнными входами. После импорта JSON создаётся отдельный проект.
4. **Экспорт JSON** записывает готовый граф v1 для CLI и плагина. Раскладка и история правок в JSON не попадают. Экспорт не заменяет сохранение проекта. В этой версии редактор не управляет DWG.

### Управление

| Действие | Способ |
| --- | --- |
| Создать граф, открыть, сохранить, сохранить как, экспортировать | Ctrl+N, Ctrl+O, Ctrl+S, Ctrl+Shift+S, Ctrl+E |
| Добавить и удалить узел | Нажать на тип слева. Для удаления выбрать карточку и нажать Del |
| Подключить или заменить вход | Перетащить связь между правым портом источника и левым портом получателя. Цвет показывает тип значения |
| Разорвать связь | Правая кнопка на входе или крестик в свойствах |
| Выбрать выход | У геометрического узла переключить «Включить в результат». Его правый порт остаётся доступным для следующих узлов |
| Оставить только преобразованную геометрию | Подключить исходный выход к `Move.geometry`, задать `dx` и `dy`. Снять флажок результата у источника и оставить у `Move` |
| Пересчитать | Включить «Авто» или нажать «Запуск» (F5). В ручном режиме после правки экспорт заблокирован до пересчёта |
| Проверить значения | Выбрать карточку и посмотреть тип, значение, время и признак кэша в разделе Watch. Нажать сообщение об ошибке для перехода к узлу |
| Переместить узел или панорамировать | Перетаскивать карточку или пустое место на поле |
| Масштаб, весь граф, авторасстановка | Колесо над полем, F, крайняя правая кнопка панели масштаба |
| Отменить или повторить действие | Ctrl+Z и Ctrl+Y. Общая история хранит до 100 действий в текущем окне |

### Предложения и MCP

В панели **AI** введите «ферма 8 м с 6 секциями» и нажмите «Предложить». Ожидаются 19 отрезков при пролёте 8000. Генератор работает локально по шаблонам треугольной и секционной фермы, сетки колонн и радиального массива. Размеры и количество элементов сверяйте в просмотре. При отсутствии параметров используются значения по умолчанию. Подключения к языковой модели нет.

**AI → JSON** открывает полный граф v1 как предложение о замене текущего графа. Справа видны исходная и новая геометрия, изменения узлов и связей. «Отклонить» сохраняет исходное состояние. «Принять» применяет весь пакет, Ctrl+Z возвращает предыдущий граф. Для обычного открытия проекта используйте Ctrl+O.

Сборка с `-Mcp` создаёт отдельный процесс для подключения внешнего MCP-клиента по `stdio`. В параметрах клиента укажите исполняемый файл `dotnet` и три аргумента из команды ниже. Подставьте абсолютные пути из своей копии репозитория. Запущенный вручную сервер ожидает строки JSON-RPC в stdin.

```powershell
dotnet "$PWD\artifacts\local\Graph.Mcp.Server.dll" --root "$PWD\examples"
```

Передавайте `--root` для выделенного каталога с тестовыми графами. Без параметра сервер использует текущий каталог. Доступ ограничивается проверкой пути. Используйте доверенные каталоги без ссылок и точек соединения. Поддерживаются ресурсы, подсказки, уведомления о прогрессе и отмена.

| Задача | Инструменты |
| --- | --- |
| Найти тип и порты | `node_search`, `node_describe`, ресурсы `graph://catalog/nodes` и `graph://schema/version/1` |
| Прочитать и проверить | `graph_get`, `graph_validate`, `graph_evaluate`, `graph_preview` с `includeSvg` |
| Подготовить и сравнить | `graph_propose_changes`, `graph_generate_proposal`, `graph_compare`, `graph_reject_proposal` |

Для проверки вызовите `graph_get` с `{"path":"truss.json"}`. В `graph_propose_changes` передайте полученные `documentId` и `revision` (в поле `baseRevision`), а также `"commands":[{"op":"setNumber","id":"half","value":80}]`. Ожидаемая ширина равна 160. Сохраните **содержимое строки** `structuredContent.graphJson` в новый файл UTF-8 с расширением `.json` без внешней оболочки ответа и откройте через **AI → JSON**. Сервер сам файл не записывает.

Сессии WPF и сервера по умолчанию раздельны. Для совместной работы нажмите кнопку **MCP** в панели инструментов редактора (доступ открывается только для текущего графа и отзывается при закрытии или открытии другого файла) и запустите сервер с флагом `--session-pipe`:

```powershell
dotnet "$PWD\artifacts\v1.0-check\Graph.Mcp.Server.dll" --root "$PWD\examples" --session-pipe nvp-editor-session-v1
```

В этом режиме `graph_get` с `path: "session"` (или без `path`) возвращает живой документ WPF, а `graph_propose_changes` передаёт предложение прямо в окно редактора с проверкой `documentId`, `baseRevision` и защитой от конкурирующих предложений (`competing_proposal`). Удалённое принятие предложений запрещено (`forbidden`). Для подключения внешних серверов предусмотрен `McpStdioClient` (allowlist, тайм-ауты, проверка схемы), а для моделей ИИ — интерфейс `IGraphModelAdapter` с полным сохранением офлайн-режима.

### Расширения (v0.7): подграфы, внешние модули `.dll` и управляемые AI/MCP-узлы

- **Подграфы (`.nvpsub.json`)** — сохраните текущий граф кнопкой **Подграф** в библиотеке WPF (или через `Subgraphs.Save`), импортируйте через **Импорт** либо передайте `--subgraphs <dir>` в `Graph.Cli`, `Graph.Mcp.Server` или `Graph.Editor.Wpf`. Внутренние ID геометрии изолируются (`{nodeId}.{port}.{index}`), рекурсия (`subgraph_cycle`) и несовместимые порты отклоняются до регистрации.
- **Внешние библиотеки узлов C# (`.dll`)** — реализуйте `IGraphNodeModule` (`ContractVersion = 1`) и загрузите сборку без пересборки `Graph.Core` через кнопку **Модуль .dll** или флаги `--ext <module.dll>` / `--ext-dir <dir>`. Пример расширения: [SampleNodeLibrary](examples/extensions/SampleNodeLibrary) (`Sample.Rectangle`, `Sample.DiagonalLength`), собираемый в `artifacts/v1.0-check/extensions/SampleNodeLibrary.dll`.
- **Управляемые AI/MCP-узлы (`AiPromptNode`, `McpToolNode`)** — поддерживают только ручной запуск (`ManualOnly = true`), тайм-аут (`TimeoutMs`), сохранение прошлого ответа при ошибке/тайм-ауте и фиксацию результата в JSON v1 / `.nvp` без секретов (`sensitive_data`). Автопересчёт (`AutoRun`) использует зафиксированный ответ и не вызывает внешние источники.

```powershell
dotnet .\artifacts\v1.0-check\Graph.Cli.dll --ext .\artifacts\v1.0-check\extensions\SampleNodeLibrary.dll --subgraphs .\subgraphs .\graph.json
dotnet .\artifacts\v1.0-check\Graph.Mcp.Server.dll --root .\examples --ext .\artifacts\v1.0-check\extensions\SampleNodeLibrary.dll --subgraphs .\subgraphs
```

### 3D и BIM (v0.8)

- **Примеры:** [frame-2floor.json](examples/3d/frame-2floor.json) (колонны `Box3D` + массив `ArrayLinear3D`, плита `Extrude`, связь `Line3D`, BIM-теги на слоях `BIM_Columns`/`BIM_Slabs`/`BIM_Braces`, `TotalVolume`, `BimTakeoff`) и [truss-3d.json](examples/3d/truss-3d.json).
- **Диагностика API в nanoCAD 26:** команда `NVPDIAG3D` проверяет создание, обновление и чтение `Line3D`, `Polyline3d`, `Solid3d`, `SubDMesh`, `PolyFaceMesh`, `BlockReference` + атрибуты/`Xrecord`, `Transient3D` и доступность `mapimgd`.
- **Специализированные агенты:** `Structural3dAgent` и `BimAuditorAgent` ([отчёт сравнения](docs/v0.8-agents-report.md)).

### MCP Streamable HTTP

Для HTTP задайте временный Bearer-токен в окружении сервера и клиента. Выполните из папки комплекта

```powershell
dotnet .\Graph.Mcp.Server.dll --root .\examples --http http://127.0.0.1:8765/mcp/ --auth-token-env NVP_MCP_TOKEN --max-concurrency 16
```

- Поддерживаются `POST /mcp` (JSON-RPC 2.0 и SSE при `Accept: text/event-stream`), `GET /mcp` (SSE-поток сессии), `DELETE /mcp` (закрытие сессии), `Mcp-Session-Id`, проверка `Origin` (`403`), Bearer-авторизация (`401`), лимит тела (`413`) и конкурентности (`429`). Инвариант L0–L4 сохраняется.
- По умолчанию HTTP слушает только loopback. Для внешнего доступа ресурс требует явного `--allow-remote` и отдельной настройки защищённого канала. Проверки совместимости и ограничения описаны в [матрице](docs/compatibility-matrix.md).

### Автономные проверки

Выполните из корня репозитория после сборки с `-Editor -Mcp`. Доступны 11 наборов, включая тесты WPF в STA, MCP по `stdio` и loopback HTTP, миграцию и план CAD без запуска nanoCAD.

```powershell
pwsh -NoProfile -File .\tools\run-all-tests.ps1 -BuildDir artifacts/v1.0-check
```

Код возврата каждого процесса должен быть 0. Проверки WPF проходят без видимого окна. Диалоги, реальные жесты мышью и масштабирование Windows требуют ручной проверки. Проверки плана CAD охватывают преобразование данных до транзакции. Фактическое поведение платформы и совместимость со сторонними MCP-клиентами требуют отдельной приёмки.

## Консоль и плагин без .NET SDK

Выполняйте команды **из корня репозитория** в PowerShell 7.3+ с Roslyn. Для консоли нужен `dotnet` с `Microsoft.NETCore.App 6.0.x`. Для сборки плагина также нужны Windows x64, `Microsoft.WindowsDesktop.App 6.0.x` и ZIP с SDK nanoCAD 26.

```powershell
dotnet --list-runtimes
$sdkZip = "$HOME\Downloads\Compressed\NC_SDK_RU_26.0.7714.4962.8915.zip"
.\tools\build-local.ps1 -SdkZip $sdkZip -Editor -Mcp -OutDir artifacts/v1.0-check
dotnet .\artifacts\v1.0-check\Graph.Tests.dll
dotnet .\artifacts\v1.0-check\Graph.Cli.dll .\examples\truss.json
```

Если нужна только консоль с тестами, используйте `.\tools\build-local.ps1` без параметров. Скрипт компилирует исходники напрямую, без MSBuild. При передаче `-SdkZip` он читает ссылки на DLL из архива в память. Копировать или распаковывать SDK в репозиторий не требуется.

Параметр `-OutDir artifacts/v1.0-check` отделяет новую DLL от ранее загруженных сборок. По умолчанию каталог сборки — `artifacts/local`. Консоль для фермы должна вывести следующие координаты в единицах чертежа.

```text
Узлов 10, отрезков 3
leftSlope  (0, 0) → (60, 35)
rightSlope  (60, 35) → (120, 0)
base  (0, 0) → (120, 0)
```

Чтобы сохранить схему, укажите новое имя файла. Каталог должен существовать, CLI не перезаписывает файлы.

```powershell
dotnet .\artifacts\v1.0-check\Graph.Cli.dll .\examples\truss.json --svg .\artifacts\preview.svg
dotnet .\artifacts\v1.0-check\Graph.Cli.dll .\examples\column-grid.json --svg .\artifacts\grid.svg
dotnet .\artifacts\v1.0-check\Graph.Cli.dll .\examples\mixed-geometry.json --svg .\artifacts\mixed.svg
```

Для проверки пересчёта сделайте копию примера и измените в ней `value` узла `half` на `80`. Вершина переместится в `(80, 35)`, правый конец основания — в `(160, 0)`. Сохраните исходный пример без изменений, его используют тесты.

## Штатная сборка с .NET SDK

Потребуются .NET SDK с поддержкой `net6.0` и для WPF и плагина пакеты разработки Windows Desktop 6. В исходной среде этой версии SDK не было, поэтому путь через MSBuild пока не проверен. Проекты запускаются независимо.

```powershell
dotnet run --project .\tests\Graph.Tests
dotnet run --project .\tests\Graph.Cli.Tests
dotnet run --project .\tests\Graph.Editing.Tests
dotnet run --project .\tests\Graph.Editor.Wpf.Tests
dotnet run --project .\tests\Graph.Mcp.Server.Tests
dotnet run --project .\src\Graph.Editor.Wpf -- .\examples\truss.json
dotnet run --project .\src\Graph.Cli -- .\examples\truss.json
dotnet build .\src\Graph.NanoCad -c Release
```

По умолчанию проект ищет `hostmgd.dll` и `hostdbmgd.dll` в `C:\Program Files\Nanosoft\nanoCAD x64 26.0\bin`. Если библиотеки находятся в другом каталоге, передайте путь к нему, например `dotnet build .\src\Graph.NanoCad -c Release "-p:NanoCadRefs=C:\SDK\include-x64"`. Эти DLL предоставляет сама платформа.

## Проверка в nanoCAD

Для приёмки 1.0.0 используйте [сценарий Skydive](docs/skydive-v1.0.md). Ниже приведён самостоятельный сценарий для базовой фермы.

1. Используйте отдельный пустой тестовый чертёж в nanoCAD 26 x64. Перейдите на вкладку модели. Пользовательские DWG не открывайте.
2. Выполните `NETLOAD` и выберите **одну** сборку плагина. Для команды с `-OutDir` выше это `artifacts\v1.0-check\Graph.NanoCad.dll`, для штатной — `src\Graph.NanoCad\bin\Release\net6.0-windows\Graph.NanoCad.dll`.
3. Выполните `NVPPREVIEW` и выберите `examples\truss.json`. Сверьте координаты в командной строке с выводом консоли. В модели не должно появиться новых объектов.
4. Выполните `NVPDRAW` и выберите тот же файл. Ожидаются три отрезка в пространстве модели, в мировой системе координат при `Z = 0`. Если они за пределами вида, покажите чертёж целиком.
5. Проверьте, что отмена операции `NVPDRAW` убирает все три отрезка. Для проверки ошибки в копии примера задайте `half` равным нулю. При выборе этой копии команда должна сообщить о нулевой длине основания и не добавить геометрию.

**`NVPDRAW` добавляет новые копии**, а для обновления связанных объектов на месте без дубликатов используйте **`NVPSYNC`** (v0.6). При изменении самой DLL закройте nanoCAD перед пересборкой и загрузите плагин заново в следующем сеансе.

### Параметрическая синхронизация с DWG (v0.6)

Привязки `OutputId → Handle`, хэши геометрии и журнал `AppliedRequestIds` сохраняются в `NamedObjectsDictionary/NVP_BINDINGS_V1/STATE` (`Xrecord`):

- `NVPSYNC` — создаёт новые или обновляет связанные объекты на месте в одной транзакции (останавливается при ручной правке).
- `NVPSYNCFORCE` — принудительно перезаписывает обнаруженные конфликты ручной правки.
- `NVPAPPLY` — подтверждает человеком запрос `cad/request_apply`, переданный из CLI или MCP (`--cad-pipe`).
- `NVPTESTROLLBACK` — проверяет атомарный откат внутри открытой транзакции при имитации сбоя.

```powershell
dotnet .\artifacts\v1.0-check\Graph.Cli.dll cad-bindings --doc <documentId>
dotnet .\artifacts\v1.0-check\Graph.Cli.dll cad-plan .\examples\truss.json --key truss --doc <documentId>
dotnet .\artifacts\v1.0-check\Graph.Cli.dll cad-request-apply .\examples\truss.json --request-id req-1 --key truss --doc <documentId>
```

Повторный `requestId` возвращает `duplicate_ignored`. Прямая удалённая запись (`cad/draw`, `cad/apply`) по-прежнему отклоняется с кодом `read_only_violation`.

### Чтение данных из nanoCAD (v0.5A, Named Pipes)

Плагин реализует только чтение (`readOnly: true`) по локальному каналу `nvp-cad-bridge-v1`:

- `NVPBRIDGE` — запускает мост, привязанный к текущему документу (`DocumentId` на основе `db.UnmanagedObject`).
- `NVPSELECT` — фиксирует разрешённую пользователем выборку и выводит сводку длин по слоям.
- `NVPBRIDGESTOP` — останавливает мост.

```powershell
dotnet .\artifacts\v1.0-check\Graph.Cli.dll cad-inspect --pipe nvp-cad-bridge-v1 --model
dotnet .\artifacts\v1.0-check\Graph.Cli.dll cad-inspect --pipe nvp-cad-bridge-v1 --doc <documentId> --model --json
```

Запросы на запись (`cad/draw`, `cad/apply`, `cad/delete` и др.) отклоняются с кодом `read_only_violation`, а смена активного документа — с кодом `document_mismatch`.

### Временная геометрия (v0.5C, `TransientManager`)

Предпросмотр отображается поверх чертежа голубым цветом (`ACI 4`) без создания объектов в пространстве модели, без записей в Undo и с сохранением `DBMOD = 0`:

- `NVPPREVIEW` — выводит текстовую сводку и отображает временный оверлей; повторный вызов заменяет предыдущий.
- `NVPCLEAR` — очищает активную временную геометрию.

```powershell
dotnet .\artifacts\v1.0-check\Graph.Cli.dll cad-preview .\examples\parametric-truss.json --doc <documentId>
dotnet .\artifacts\v1.0-check\Graph.Cli.dll cad-preview --clear --doc <documentId>
```

Оверлей автоматически очищается при смене или закрытии документа, остановке моста (`NVPBRIDGESTOP`) и истечении таймера аренды (`--lease-ms`).

## Формат графа

Файл JSON в UTF-8 размером до 256 КиБ содержит `version` со значением `1`, массив `nodes` из 1–256 узлов и непустой массив `outputs`. В `outputs` перечисляются уникальные идентификаторы геометрических узлов, включая списки. Полный перечень типов, портов, ограничений и признак `IsOutputCandidate` заданы в [NodeCatalog](src/Graph.Core/NodeCatalog.cs). Лимит коллекции — 4096 элементов.

Каждый узел имеет `type` и уникальный `id` длиной от 1 до 32 символов. Допустимы буквы, цифры, `_` и `-`. Регистр важен. Значение каждого порта в `inputs` — идентификатор узла-источника.

| Тип | Поля помимо `id` и `type` | Результат |
| --- | --- | --- |
| `Number` | `value` — конечное число | Число |
| `Boolean`, `String` | `value` соответствующего типа | Логическое значение или текст |
| `Add` | `inputs.a`, `inputs.b` — числа | Сумма |
| `Point` | `inputs.x`, `inputs.y` — числа | Точка XY |
| `Line` | `inputs.start`, `inputs.end` — разные точки | Отрезок |
| `Circle` | `center`, `radius` в `inputs` | Окружность |
| `Arc` | `center`, `radius`, `startAngle`, `endAngle` в `inputs` | Дуга с углами в градусах |
| `Polyline` | `inputs.points` — минимум две точки | Открытая полилиния |

Размах дуги равен `endAngle - startAngle`. Отрицательное значение означает обход по часовой стрелке. Для такой дуги плагин меняет порядок концов для записи против часовой стрелки вокруг +Z. Ровно один оборот записывается как окружность. При размахе свыше 360° по модулю проекция показывает полный круг, но плагин отклоняет весь план до начала транзакции.

Узлы можно перечислять в любом порядке. До записи вычислитель проверяет весь граф, включая узлы вне выбранных выходов. Циклы, пропущенные ссылки, несовместимые типы, лишние и повторяющиеся поля, переполнение и нулевая длина отрезка приводят к ошибке.
