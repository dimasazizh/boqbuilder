# BOQBuilder MEP takeoff

The C# / Avalonia desktop in `Desktop/` owns navigation, marks, undo, calibration and review. It starts `engine.py` over private standard input/output for PyMuPDF rendering, CAD analysis, OCR and Revu export. The engine and OCR worker use the same Python environment. Windows source launches and builds automatically provision the .NET 10 SDK. On macOS install the native .NET 10 SDK. The source launchers use `dotnet run` and restore NuGet dependencies. Packaged builds include their own .NET and Python runtimes. Allow roughly 100–180 MB for the self-contained .NET / Avalonia portion per architecture before measuring the whole build.

## Windows setup

Double-click `Launch.cmd` to start the viewer. Both Windows scripts use `setup_dotnet.ps1` to find a stable .NET 10 SDK. If missing, they download the current 10.0 x64 SDK archive from Microsoft, verify its SHA-512 checksum and install under `%LOCALAPPDATA%\BOQBuilder\dotnet10` without changing PATH. Allow roughly 1 GB of setup space outside the distribution. `global.json` selects the latest installed stable 10.0 feature band. Both `Launch.cmd` and `build.ps1` run `setup_env.cmd` first. If setup cannot find 64-bit Python 3.12 with Tk, it runs `install_python.ps1` to download Python 3.12.10 x64 from python.org, verify the Python Software Foundation signature and install Python with Tk for your Windows account without changing PATH. It then creates `.boq-env` and installs dependencies. The environment is intentionally excluded from source distributions. For a custom Python location, set `$env:BOQ_PYTHON = "C:\path\to\python.exe"` in PowerShell and run `.\Launch.cmd` in that window. An existing environment takes priority. Internet access is needed for first setup. Source runs and builds use the same ONNX weights and Python libraries. The packaged OCR process reuses boq-engine.exe. Old .deps, .build-venv and build/ocr directories are ignored. They are not automatically deleted.

- `Launch.cmd cpu` selects CPU inference without downloading a GPU provider. The default is auto.
- `.\build.ps1` produces the self-contained Windows app under `dist\BOQBuilder` and a separate OCR ZIP under `dist\packages`. The app includes .NET, Computer Vision, training, AUTO TRACE and both Revu templates. The Windows build drops OpenCV's FFmpeg video DLL.
- `.\build.ps1 -IncludeProjectData` also includes private reference images, annotations and trained tower model files. Keep this build local. The original drawings are never distributed.
- `-OcrDevice cpu` sets the packaged default. Other choices are auto, winml, nvidia, amd and intel. Use `-NoOCR` to omit the optional OCR package and its installer. Use `-Python 'C:\path\to\python.exe'` to choose the base interpreter on first setup.
- Keep all files under dist\BOQBuilder together. The build reports unpacked bytes, warns at 600 MB and fails at 1,000,000,000 bytes or more. It also rejects PDF files and bundled Paddle or CUDA binaries. Failed builds must not be distributed. Build tools, source environments, system GPU providers and local OCR caches are outside the package limit.

Build in powershell with this command:
powershell -ExecutionPolicy Bypass -File .\build.ps1

## macOS setup

Use macOS 15 or newer with native Python 3.12 and the .NET 10 SDK. The [OpenCV wheels](https://pypi.org/project/opencv-python-headless/5.1.0.95/) set the OS minimum. Run these commands from the project directory. Use a separate checkout or environment on each OS and architecture.

- `bash Launch.command` creates the local environment and opens the viewer. Use `bash Launch.command cpu` to disable Core ML. Set `BOQ_PYTHON` to your Python 3.12 executable if needed.
- `bash build_mac.sh` produces a local .app for the build host under dist/osx-arm64 or dist/osx-x64. Build on each target architecture in a native shell. Additional options are `--cpu`, `--no-ocr` and `--include-project-data`. The same size and private-data rules apply. Keep the entire bundle together. This script does not perform Developer ID signing or notarization.
- Automatic OCR requests [Core ML through ONNX Runtime](https://onnxruntime.ai/docs/execution-providers/CoreML-ExecutionProvider.html) with CPU support for unsupported graph operations. If initialization or inference fails, OCR retries the job on CPU. The cache is under ~/BOQBuilder/ocr. Treat it as private.

## PDF viewer and scale

**Options → Themes** defaults to System and follows changes while the viewer is open. Select Light or Dark to override it. Closing the window saves the theme, panel layout, selected sidebar tab, column order, widths, visibility, sort and grouping in `view.json` in the configured settings folder. The settings file excludes marks, document paths and group names.

**Options → System folders** sets the locations of settings and logs, the current training library, OCR packages and the OCR cache. Use **Browse** or enter absolute paths. **PORTABLE** fills in folders under `BOQBuilderData` beside the executable. **DEFAULT** fills in the usual per-user paths. Close other instances, then select **Apply** and confirm to move application data. Existing destination files block the move. Source drawings stay where they are. Keep the portable data folder with your own installation and out of public releases. The Windows build protects portable data in the previous output folder and skips cleanup of source builds containing portable data.

The window starts maximized. Drag the inner divider of the Pages / Bookmarks sidebar or the top edge of the Markups list to resize it. The first two toolbar buttons toggle these panels independently. Search or filter takeoffs across all pages and select a row to jump to its sheet and zoom to the mark. Drag a column header to the blue insertion line to reorder it. Click to sort, drag the edge to resize and use Columns to hide or restore fields. Click a header to sort and group by that column. Click again to reverse the order. The blue underline marks the active column. Reordering preserves it. Hiding it selects the first visible column. Clear the Group by checkbox for sorting alone. Groups total the filtered lengths, count markers and areas with each sheet's scale. A missing scale flags the affected total. Original PDF annotations are separate from this list.

Polylength, Area and calibration tools snap to nearby vector edges and endpoints, including approximated curves. A blue square marks the target. Hold Shift for horizontal or vertical alignment, or Alt / Option to bypass snapping. Scanned pixels have no vector geometry. Undo uses Ctrl / Command + Z. Redo uses Ctrl / Command + Shift + Z or Ctrl + Y. A new edit clears that page's redo stack.

- The icon strip stays visible when you collapse the sidebar. Click an icon to reopen its panel. Resize thumbnails with the slider or the wheel over the panel. Hold Shift to bypass wheel resizing. **Find in PDF** can include detected labels and leaders. Leader searches match the associated label or its source. Enter a page number and press Return, or use the arrows. Fit width, fit page, rotation and zoom share the bottom page navigation bar above the markup list. Find next wraps through the PDF text layer. Turn on **PDF marks** to show the original annotations without feeding them to OCR or changing the export. The light and dark themes leave the drawing white. Use Ctrl on Windows or Command on Mac with O, F or P to open, find or print.
- Print sends the entire original to the default printer after confirmation. Windows requires a PDF reader registered for the print action. macOS uses lp. Open the exported PDF to print takeoff marks.
- Open Measurements on the vertical icon strip. Click vertices for Polylength or Area, double-click to finish and use Escape to discard the draft. Count places one marker per click. Find symbols uses a dragged sample and exposes Match %. Undo, marks and scale overrides are per page and stay in memory until the file closes. Rotation is view-only. Choose the page range independently in AUTO TRACE and Export. **Options → Features** sets the page scope for search, OCR, review and other drawing tools. Manual drawing and undo stay page-local. Cancellation retains completed pages.
- Open the Set scale tab using the diagonal ruler after Area. Check the grid result before measuring. Choose a preset or enter paper and real lengths with units. For example, 2 cm = 3 m means 1:150. Add preset remembers the X ratio for this session. To measure the paper length, click **Calibrate**, drag or pick two points, enter the known real length, then **Apply scale**. Esc exits calibration.
- Choose Current, All or a range such as `1,3-5`. Only apply one scale to sheets printed at the same size. Separate Y scale handles unequal axes in original PDF coordinates. Precision controls the PDF caption and measure dictionary. CSV metres retain four decimal places. **Auto Scale** removes manual overrides for the selected pages. Verify a known dimension in the receiving PDF application before using exported quantities.

### Editing and exporting

Use the arrow beside the hand to select BOQBuilder markups. Original PDF annotations remain separate.

- Drag from empty space to add intersecting markups to the selection. Ctrl-drag subtracts them. Drag a selected markup to move the group.
- Shift + left-click adds a point or Bézier handle. Shift + right-click deselects it. Drag a selected point to move the set. Hold Alt to bypass snapping to drawing lines and other markups. Escape clears the selection. Delete removes selected points or handles first, otherwise the selected markups.
- Right-click a line or area to add a point, curve or straighten a segment, or change selected points to smooth curves, one-sided sharp curves or hard corners. Drag the round controls to shape the curve. Count markers retain rectangular resize handles. The editable curves stay in memory while the drawing is open. Measurements and exports use the same finely subdivided path.
- In dialogs and during cancellable operations, Escape asks for confirmation before closing or stopping. Some operations finish the current step first.

**Export** accepts PDF, CSV or both. Entire document keeps the original sheet order, including unmarked pages. Clear **Keep all pages together** to create numbered files. Combined PDF exports retain existing annotations. Separate marked sheets follow the standalone review-copy behavior and replace existing annotations with the takeoff marks. The optional BOQ summary totals the selected pages. CSV-only export keeps the unsaved PDF reminder.

## Optional OCR on Windows

**For users** — Open **Options → Features** on the top toolbar, then **Download OCR**. The app installs both PP-OCRv4 models, ONNX Runtime, DirectML and Windows ML bindings in one operation under `%LOCALAPPDATA%\BOQBuilder\packages\ocr\<SHA256>`. It verifies the ZIP against the digest embedded in the app and checks both models on CPU before making them available. No separate Python installation is required. The current drawing stays open.

Cancel keeps a partial download. **Resume download** continues it when the server supports byte ranges. **Install from ZIP** accepts the matching release archive offline. **Repair OCR** installs a checked replacement. **Uninstall OCR** removes this package version and leaves documents, training data and cached recognition results intact. Builds with the same archive digest share the installation.

**For maintainers** — Run `.\build.ps1`. Upload the exact `boq-ocr-win-x64-<SHA256>.zip` printed by the build to the GitHub release tagged `ocr-win-x64` in `dimasazizh/boqbuilder`. The release asset must be readable without authentication for in-app downloads. Keep older assets available for older app builds. To use another HTTPS host, build with `.\build.ps1 -OcrBaseUrl 'https://example.org/boq/packages'` and publish the ZIP under that directory. The build does not publish files.

Distribute only the contents of `dist\BOQBuilder` for the base app. Do not recompress or rename the OCR asset. The size check counts the base app and one unpacked OCR package. Source launches still use the development environment and macOS retains its existing packaging.

## OCR devices

On Windows 11 24H2 and newer, automatic mode tries the Windows ML NVIDIA, AMD and Intel GPU providers, then DirectML, then CPU. Earlier Windows builds try DirectML followed by CPU. A specific vendor selection retains CPU fallback. BOQ_OCR_DEVICE overrides the packaged preference. Both models use the same ONNX Runtime installation. The status bar reports the OCR session provider, including CPU fallback or a cache hit. Some operations may still run on CPU in a GPU session. Desktop exceptions are logged to %LOCALAPPDATA%\BOQBuilder\desktop-error.log on Windows.

Windows GPU discovery requires Windows 11 24H2 or later, compatible drivers and Windows App Runtime 2.x. Windows may download vendor components separately during the first GPU session. A GPU worker with no progress for four minutes is stopped. Progress reports the selected provider or cache hit. Errors and cached OCR results are stored under %LOCALAPPDATA%\BOQBuilder\ocr. Treat the cache as private project data. Close the app and clear the cache to force fresh inference.

After source setup, use `.boq-env/bin/python -m unittest` on Mac or `.\.boq-env\Scripts\python.exe -m unittest` for tests. Use this same interpreter for the scripts below.

## OCR and pipe networks

1. Open the original sheet. **Detect text** decodes CAD strokes first. The ONNX reader groups remaining candidate lettering into 432 dpi batches. **Full OCR** scans the entire VAC text layer in overlapping tiles for a second check. Sheets without the layer use full-page tiles without PDF annotations. Progress counts completed batches and estimates remaining inference time after the first batch. **Cancel** stops the worker. Temporary tiles are removed when the scan finishes or is cancelled.
2. Enable **Labels** and **Leaders**. Zoom in to see the recognition source and OCR score. Only engineering callouts are displayed. An OCR score measures text recognition, not whether the leader has been matched to the right pipe. OCR-only labels below 80% are excluded from assignments.
3. Choose **Pipe network** for CHWS, CHWR and DR together. The tracer automatically detects text if needed. Use **Trace lines** instead for one layer. **AUTO TRACE** also uses detected labels, but repeated layouts can retain sizes from the reference floor. Undo a previous trace before trying another mode. Network tracing requires the tower's vector pipe layers, even if OCR can read a scan.
4. A shared CHWS/R leader can size both supply and return. Branches stay separate. The tracer carries unambiguous sizes through bends and can fill a straight intervening segment when both neighboring mains agree. Crossings without an endpoint are not junctions.
5. **Review unresolved** zooms to each flagged route with a highlighted bounding box. Use **Previous** and **Next** to move between flagged items. For size issues, enter a pipe diameter in mm and choose **Set size**. For connection warnings, inspect the route geometry. Check the page scale and export the PDF and CSV. Overlays are for review only.

For the manual benchmark, run `python validate_sizes.py --network` and `python validate_sizes.py --network --ocr` with the original #219 PDFs and the held-out JSON data prepared by learn.py. Compare floors.csv in outputs/size-validation-network and outputs/size-validation-network-ocr. These modes use the same geometry and bypass repeated-floor transfer. The full tower comparison is `python validate_sizes.py --ocr`. Each run refreshes its own report directory.

## Review a sheet

1. Open a PDF. Review one sheet at a time. The viewer honors page rotation, stores unrotated coordinates and initially hides existing annotations. Wheel to zoom and middle-drag to pan.
2. Type a specific Subject or choose a preset. The subject labels your results. It does not classify the drawing.
3. For double-line ducts or trays choose a CAD layer and **Pair edges**. Try the Level 41 file and layer `0-MSP-VAC-DUCT SA`. This finds horizontal or vertical edges 1–40 points apart whose ends align within one point. It misses offsets, bends and branches and can pair unrelated edges.
4. For the tower pipes select **Trace lines** separately on 0-MSP-VAC-CHWS, 0-MSP-VAC-CHWR and 0-MSP-VAC-DR. Each layer supplies its own system, overriding the Subject field. The tracer reads vector callouts and joins equal diameters around elbows and through tees on that layer. At a three-way tie it keeps the straight path continuous and measures the branch separately. Unresolved sizes remain orange. Trace other layers with a manual Subject. Undo before trying another method on the same pipes.
5. For lighting, sprinklers or valves select **Find symbols** and drag a tight box around one example. Matching includes the example and searches the sheet at the same orientation and size, up to 500 hits. Increase Match % to reduce false positives. Check legends and repeated searches for duplicates. Raster sheets support symbol matching and manual marks.
6. With the selection arrow, right-click an edge and choose **Delete selected markups** to remove the selection. Use **Polylength** or **Count** for omissions. Undo reverses one action. Check every result before using quantities.
7. Check the scale button and status bar. The app finds horizontal and vertical lines on GRID or AXIS layers, reads exterior dimensions in mm and sums subdivisions. The shortest confirmed adjacent bay sets the scale, rounded to an integer denominator within 0.2%. At least two bays must agree. Use manual calibration if missing or incorrect. Check against a known distance. One scale applies to the whole sheet.
8. Export each marked page before closing the file. Choose a new filename. The single-sheet copy replaces existing annotations with Revu Polylength routes and grouped triangle Counts at box centers. Rise/drop starts at zero. An unambiguous exact subject and measurement type on the source page supplies the label and custom column data. Verify copied values. Generic model subjects may have blank columns. The semicolon CSV has one row per route or marker and coordinates in points from the top left. It does not sync subsequent Revu edits.

## Editing markups

Double-click Subject, Label, Status or Color to open the property editor. Ctrl-click on Windows or Command-click on macOS to select individual rows. Shift-click selects a range. Use **Edit selected** to update several rows, including across pages. Only checked properties change. Choose a color swatch or type a six-digit hex color. Undo and redo apply separately on each affected page. The CSV includes status and color. The PDF stores the annotation color and a custom BOQStatus value, separate from Revu's review workflow.

## MEP training and review

Open **Tracing Model Manager**, choose **Add model**, select a training folder, name the model and click **Train model**. Start with one unlocked PDF or a folder of drawings. Subfolders are included. Filenames, page sizes and revision numbers are unrestricted. Put held-out drawings under `validation/` to compare proposal counts with annotation counts without training on them. A route can produce multiple segments, so these counts do not measure detection accuracy.

- Use editable PDF line or polylength annotations with a Subject near corresponding vector geometry. The model learns the most frequent subject per layer or unlayered stroke style. Keep size-specific subjects off shared layers. Verify scale, size and routing separately. Scans can supply symbol examples, but require manual tracing for routes.
- Use square, circle, stamp or Revu polygon-count annotations around fixtures, equipment, fittings and accessories. The underlying page must show the actual symbol. For automatic legend extraction, put sheets in `legends/` or include a Legend heading. The extractor expects selectable text with the symbol immediately to its left. Inspect the previews for cropped graphics or stray text. Matching uses similar printed sizes and quarter turns.
- Optional `systems.csv` in the selected folder maps exact CAD layers. Use a UTF-8 comma-separated header `system,subject,layer,kind` and rows such as `Fire protection,Sprinkler pipe,FP-MAIN,line` or `HVAC,Supply air,SA-OUTLINE,duct`. Use `line` for centerlines, `duct` for paired parallel edges or `ignore` to skip a layer. Rules override learned layer names. Unmapped layers can match common HVAC, ACV, plumbing, fire, electrical, low-voltage and medical gas codes.
- Optional `schedule.csv` uses `subject,quantity` and exact subject names, for example `Sprinkler head,120`. **Export** can add a BOQ summary of the selected pages. Entire document mode compares counts with the active model's schedule. Only loaded BOQBuilder markups contribute. Rejected items stay in the review files and are excluded from BOQ totals. Verify unresolved quantities before use.

**Tracing Model Manager** shows the source tree, training and validation results, and symbol previews. Choose **Library location** to switch storage folders. Existing libraries stay in place. Rename updates the display name. Remove model archives the model under a removed- prefix in the same folder. Click **×** beside a file, or Shift-click a range and choose **Remove selected**. These changes leave the originals on disk. Use **Undo**, **Redo** or **Revert** to revise the list. **Apply** starts retraining after confirmation. Apply or revert pending changes before closing or switching models. Removing a file drops corrections linked to that file. Older corrections without a recorded source are retained. Switching to a different training folder clears previous feedback. Cancelling leaves the model unchanged.

Select the active model in **CAD layers** or **AUTO TRACE**. The extra model checkboxes in AUTO TRACE apply only to that run. Set the range and GPU preference, then click **START**. **STOP** keeps completed pages. The progress bar and timestamped log show device changes, errors and results. Repeated marks with identical subjects and geometry are added only once per page. Check the active model before using Learn selected or comparing a schedule. Choose a subject in Tracing Model Manager or enable **Trace all MEP subjects** in Measurements. **AUTO TRACE** proposes CAD segments, elbow, tee and cross candidates, and matching symbols. Review the proposals, especially overlapping systems, dashed runs, junctions and annotations that share a layer.

Correct the subject or set status to Rejected, then use **Learn selected**. This also accepts selected positive examples. It updates the active model for subsequent traces. Use **Train model** with the existing source list to carry the corrections forward. Existing marks stay in place. Remove obsolete results before tracing again. Ordinary edits and deletions do not train the model.

PDF rendering, legend parsing and CAD geometry run on CPU. For symbol examples, a separate worker uploads each grayscale sheet once and uses OpenCV OpenCL for crop contrast checks and resizing. Validation and MEP AUTO TRACE use the same backend for rotated template matching and peak detection. The GPU name identifies the selected OpenCL device. OpenCV can run individual operations on CPU. If the worker fails or times out, the current batch or rotation retries on CPU and the remaining image work stays on CPU for that run. Layer probabilities and symbol prototypes use an independent OpenCL fitting worker with CPU fallback. No additional driver or GPU library is bundled.

The training window shows the current stage's device and an overall estimate using weighted page counts. Small datasets may spend more time starting the GPU worker than they save. Cancel retains the previous model. Runs in the chosen library (by default the account’s local BOQBuilder/training folder) contain private sample data and paths. Keep them outside distribution folders.

### Checking GPU activity

In Windows Task Manager open **Details** and enable **PID**, **GPU** and **GPU engine**. Match the PID in the training or AUTO TRACE window while symbol processing runs. Each sheet in AUTO TRACE can start a different worker. The desktop UI also uses graphics resources, so check the worker PID specifically. Short operations can finish between samples.

**OpenCL GPU selected** reports a GPU context. It cannot confirm every OpenCV operation ran on that GPU. **GPU computation completed** means the fitting kernel completed and its output was read back. A subsequent validation failure still causes a CPU retry. **GPU fallback details** in the status bar lists reported failures for the latest operation, including OCR provider errors when OCR switches to CPU. CPU-only stages and cached results do not trigger a warning.

AUTO TRACE estimates progress from sheets, layers and template rotations. Cancel stops at the next checkpoint, keeps results from completed sheets and discards the unfinished sheet.

For command-line training use `python -B learn.py TRAINING_FOLDER NEW_OUTPUT_FOLDER`. This writes a model without activating it.

## Legacy tower model only

Place one PDF per trade and revision in `samples/DWF/` beside the source tree. The filename patterns are `*Duct*#214.pdf`, `*Pipe*#214.pdf`, `*Duct*#219.pdf` and `*Pipe*#219.pdf`. Keep the original page labels and editable Revu polylength annotations. Revision #214 supplies training examples and #219 supplies validation examples. The current training script expects this project's labels and CAD layers. From the repository root on Windows run `.\.boq-env\Scripts\python.exe -B learn.py --tower` after source setup. Generated references are private and live in `outputs/model/`.

Open the matching tower drawing, choose Duct or Pipe and click **AUTO TRACE**. Only use aligned, unrotated 2384 × 1684 pt sheets of the same trade and project. The tool keeps bends in each predicted route. Review the result and confirm the scale before export. Vertical work remains manual.

### Route sizes and Revu columns

The size reader targets the single-stroke lettering on this project's 0-MSP-VAC-TEXT layer. It matches duct sizes to nearby same-system runs. Pipe labels use leader endpoints when available and can carry along connected segments through two-way junctions. Repeated layouts retain the matching training subject even if a nearby label differs. The size source column in CSV identifies those cases.

- Green shows direct callout or leader evidence. Blue shows sizes inferred through connected runs. Gray covers manual lines and unconfirmed reference transfers.
- Purple flags conflicts. A transferred reference may still have its original size. Conflicting network evidence leaves the size blank.
- Orange shows unresolved routes with no inferred size. Check these before pricing.
- Red flags a possible connection error when a traced route turns back by more than 135 degrees. Inspect the highlighted geometry before exporting.

For rectangular ducts the subject supplies D1 and D2 in mm. The Revu formula calculates area in square metres as 2 × (D1 + D2) × measured metres × 1.15 / 1000. Pipe subjects supply System and Diameter. CD on the drawing becomes DR in the takeoff. Sized Polylengths leave unrelated comments and specifications blank. Each trade uses its own column layout. A drawing without definitions uses the matching extracted #219 schema in templates/. No held-out size values are used to assign predictions.

Run `python validate_sizes.py` after training. It regenerates outputs/size-validation with L41 and L56 PDF examples, per-floor and per-subject totals, individual route evidence, and manual subject/column discrepancies. The original subject is the scoring reference. Manual and predicted area comparisons both use plan lengths, without vertical work. The manual sheet's displayed Revu metres are included separately.

For each trade, sum Exact_m and divide by Sized_system_match_m to measure exact subject agreement on sized, system-matched predicted lengths. Divide summed Manual_exact_covered_m by summed Manual_m for end-to-end manual coverage. A nearby run with the same exact subject counts within the same tolerance as route validation below. These are directional length metrics. Multiple parallel runs can share a match. Scores include repeated floor transfers and should not be interpreted as independent OCR accuracy. Development used the validation results for refinement.

Run `python learn.py` to rebuild the forests, layer mappings and evaluation. The first run caches annotation-free drawing renders and Revu labels in outputs/model. Use a fresh cache if the original PDFs change. Keep the training images and JSON files together with the models. They contain project data.

### Validation on revision #219

Training used 5,186 duct and 3,379 pipe polylines from #214. L59 duct had no usable polylines. Both trades excluded L41, L46, L51, L56, L61, L66, L71, LMR and ROOF from training. There is no pipe roof sheet. The two BERANTAKAN sheets were excluded. The split tests different floors of one building, including near-identical layouts.

The model finds the closest training drawing using a grayscale thumbnail. A 32-tree classifier checks local image differences along its routes. Training examples come from matching each training floor to another training floor. Positive examples require 70% same-system route overlap. With fewer than ten accepted routes the tool switches to CAD lines. For piping it traces CHWS, CHWR and DR separately and joins aligned dashes at the tower drawing's return and drain gap spacings. The original results below predate the dashed-pipe fix. For L41 use Pipe and AUTO TRACE on a fresh sheet. Trace lines handles one selected layer only.

The CAD fallback was added after reviewing initial validation failures. These are development results. A separate project is needed for an independent test. The initial run is in outputs/template-only.csv.

| Trade | Revu m | Manual plan m | Predicted m | Precision | Recall |
|---|---:|---:|---:|---:|---:|
| Duct | 4695.22 | 4570.76 | 3238.20 | 84.6% | 60.9% |
| Pipe | 4628.72 | 4426.08 | 3017.42 | 99.7% | 75.3% |

Repeated layouts L56, L61, L66 and L71 reached 99.95% duct and 97.99% pipe recall. CAD fallback on the remaining sheets reached 16.97% duct and 48.60% pipe recall. Check those sheets manually.

In outputs/comparison.csv filter System to ALL for floor totals. Detail rows subdivide those totals. Revu_m sums displayed polyline metres including rise/drop where recorded. Both plan lengths use vertex distances at nominal 1:100. Original scale calibration and rounding can differ. Polygons, accessories, counts, insulation area and fitting allowances are outside this comparison.

Precision is the fraction of predicted length near manual routes. Recall measures the reverse. The check samples approximately every PDF point against a six-point-wide raster stroke of the same Revu system label, roughly ±106 mm at 1:100. Nearby parallel lines may share matches. This does not verify sizes or unique run counts. CAD fragments and Revu polylines have different segmentation.

Review PDF pages follow L41, L46, L51, L56, L61, L66, L71, LMR, then ROOF for ducts. Orange shows manual routes and blue shows predictions. Filter by annotation author to isolate either set.

## License

BOQBuilder source is offered under AGPL-3.0-only. See LICENSE. Sample drawings, schedules and generated project outputs are excluded. Keep these and installed dependencies out of public repositories.
