# BOQBuilder MEP takeoff

## Windows setup

Use 64-bit Python 3.12 with Tk. Double-click `Launch.cmd` to install missing dependencies in the shared `.boq-env` and start the viewer. Internet access is needed for first setup. Source runs and builds use the same ONNX weights and Python libraries. The packaged OCR process reuses BOQBuilder.exe. Old .deps, .build-venv and build/ocr directories are ignored. They are not automatically deleted.

- `Launch.cmd cpu` selects CPU inference without downloading a GPU provider. The default is auto.
- `.\build.ps1` packages the viewer, PP-OCRv4 ONNX detector and recognizer, and both Revu templates.
- `.\build.ps1 -IncludeProjectData` also includes private reference images, annotations and trained tower model files. Keep this build local. The original drawings are never distributed.
- `-OcrDevice cpu` sets the packaged default. Other choices are auto, winml, nvidia, amd and intel. Use `-NoOCR` for CAD only. Use `-Python 'C:\path\to\python.exe'` to choose the base interpreter on first setup.
- Keep all files under dist\BOQBuilder together. The build reports unpacked bytes, warns at 600 MB and fails at 1,000,000,000 bytes or more. It also rejects PDF files and bundled Paddle or CUDA binaries. Failed builds must not be distributed. Build tools, source environments, system GPU providers and local OCR caches are outside the package limit.

## OCR devices

Automatic mode tries Windows ML NVIDIA TensorRT RTX, AMD GPU, Intel OpenVINO GPU, then ONNX Runtime CPU. A specific GPU selection retains CPU fallback. BOQ_OCR_DEVICE overrides the packaged preference. CPU and GPU use identical PP-OCRv4 ONNX weights from rapidocr-onnxruntime 1.4.4. Only the detection and recognition weights are packaged. The Windows ML wheel provides CPU inference too.

GPU discovery requires Windows 11 24H2 or later, compatible drivers and Windows App Runtime 2.x. Windows may download vendor components separately during the first GPU session. A GPU worker with no progress for four minutes is stopped. Progress reports the selected provider or cache hit. Errors and cached OCR results are stored under %LOCALAPPDATA%\BOQBuilder\ocr. Treat the cache as private project data. Close the app and clear the cache to force fresh inference.

After source setup, use `.\.boq-env\Scripts\python.exe -m unittest` for tests. Use this same interpreter for the scripts below.

## OCR and pipe networks

1. Open the original sheet. **Detect text** decodes CAD strokes first. The ONNX reader groups remaining candidate lettering into 432 dpi batches. **Full OCR** scans the entire VAC text layer in overlapping tiles for a second check. Sheets without the layer use full-page tiles without PDF annotations. Progress counts completed batches and estimates remaining inference time after the first batch. **Cancel OCR** stops the worker. Temporary tiles are removed when the scan finishes or is cancelled.
2. Enable **Show labels** and **Show leaders**. Zoom in to see the recognition source and OCR score. Only engineering callouts are displayed. An OCR score measures text recognition, not whether the leader has been matched to the right pipe. OCR-only labels below 80% are excluded from assignments.
3. Choose **Trace pipe network** for CHWS, CHWR and DR together. The tracer automatically detects text if needed. Use **Trace lines** instead for one layer. **Tower model** also uses detected labels, but repeated layouts can retain sizes from the reference floor. Undo a previous trace before trying another mode. Network tracing requires the tower's vector pipe layers, even if OCR can read a scan.
4. A shared CHWS/R leader can size both supply and return. Branches stay separate. The tracer carries unambiguous sizes through bends and can fill a straight intervening segment when both neighboring mains agree. Crossings without an endpoint are not junctions.
5. **Review unresolved** zooms to each flagged route with a temporary dashed highlight. For size issues, enter a pipe diameter in mm or cancel to skip. For connection warnings, inspect the route geometry. Check the page scale and export the PDF and CSV. Overlays are for review only.

For the manual benchmark, run `python validate_sizes.py --network` and `python validate_sizes.py --network --ocr` with the original #219 PDFs and the held-out JSON data prepared by learn.py. Compare floors.csv in outputs/size-validation-network and outputs/size-validation-network-ocr. These modes use the same geometry and bypass repeated-floor transfer. The full tower comparison is `python validate_sizes.py --ocr`. Each run refreshes its own report directory.

## Review a sheet

1. Open a PDF. Review one sheet at a time. The view uses the original unrotated coordinates and hides annotations. Wheel to zoom and middle-drag to pan.
2. Type a specific Subject or choose a preset. The subject labels your results. It does not classify the drawing.
3. For double-line ducts or trays choose a CAD layer and **Pair edges**. Try the Level 41 file and layer `0-MSP-VAC-DUCT SA`. This finds horizontal or vertical edges 1–40 points apart whose ends align within one point. It misses offsets, bends and branches and can pair unrelated edges.
4. For the tower pipes select **Trace lines** separately on 0-MSP-VAC-CHWS, 0-MSP-VAC-CHWR and 0-MSP-VAC-DR. Each layer supplies its own system, overriding the Subject field. The tracer reads vector callouts and joins equal diameters around elbows and through tees on that layer. At a three-way tie it keeps the straight path continuous and measures the branch separately. Unresolved sizes remain orange. Trace other layers with a manual Subject. Undo before trying another method on the same pipes.
5. For lighting, sprinklers or valves select **Find symbols** and drag a tight box around one example. Matching includes the example and searches the sheet at the same orientation and size, up to 500 hits. Increase Match % to reduce false positives. Check legends and repeated searches for duplicates. Raster sheets support symbol matching and manual marks.
6. Right-click an edge to remove a mark. Use **Add line** or **Add box** for omissions. Undo reverses one action. Check every result before using quantities.
7. Check the scale field and status bar. The app finds horizontal and vertical lines on GRID or AXIS layers, reads exterior dimensions in mm and sums subdivisions. The shortest confirmed adjacent bay sets the scale, rounded to an integer denominator within 0.2%. At least two bays must agree. Enter the denominator manually if blank. Check against a known distance. One scale applies to the whole sheet.
8. Export before changing sheets. Choose a new filename. The single-sheet copy replaces existing annotations with Revu Polylength routes and grouped triangle Counts at box centers. Rise/drop starts at zero. An unambiguous exact subject and measurement type on the source page supplies the label and custom column data. Verify copied values. Generic model subjects may have blank columns. The semicolon CSV has one row per route or marker and coordinates in points from the top left. It does not sync subsequent Revu edits.

## Trained tower model

Open the matching tower drawing, choose Duct or Pipe and click **Tower model**. Only use aligned, unrotated 2384 × 1684 pt sheets of the same trade and project. The tool keeps bends in each predicted route. Review the result and confirm the scale before export. Vertical work remains manual.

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

The model finds the closest training drawing using a grayscale thumbnail. A 32-tree classifier checks local image differences along its routes. Training examples come from matching each training floor to another training floor. Positive examples require 70% same-system route overlap. With fewer than ten accepted routes the tool switches to CAD lines. For piping it traces CHWS, CHWR and DR separately and joins aligned dashes at the tower drawing's return and drain gap spacings. The original results below predate the dashed-pipe fix. For L41 use Pipe and Tower model on a fresh sheet. Trace lines handles one selected layer only.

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
