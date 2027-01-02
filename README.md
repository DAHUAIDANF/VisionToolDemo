**Language**: [English](README.md) | [简体中文](README.zh.md)

---

# VisionToolDemo — Vision Inspection Workbench (WPF)

A desktop vision inspection and automation workbench built with C# / .NET 8 + WPF, aimed at **continuous production lines** rather than demos: 199 operators with 791 parameters, all Chinese-named with per-parameter hints and structured, judgeable results; plus industrial communication (PLC / OPC UA / MQTT), resumable batch processing, run archiving, a tray-array monitor wall, and button-level permission auditing.

Pipeline orchestration, geometric measurement, 3D point clouds, OCR / barcode, deep-learning training and inference, tray multi-slot positioning, SPC process capability, and multi-source fusion anomaly detection all live in one operator and workflow-node system.

## Features

- **Vision pipeline**: operator chain (one instance per step, every result traceable), source / result / ROI views, ROI selection matching the real mouse position
- **Operator library (199 operators · 791 parameters, Chinese parameter names with per-parameter tips)**
  - Preprocessing / enhancement: grayscale, threshold & binarization, filters, morphology, edges, resize & rotate, paint
  - Localization & matching: template matching, multi-scale template, shape matching, template difference, feature-point matching, stereo SGBM
  - Geometric measurement: distance, angle (3-point / between two lines), circle, line, ellipse, area & perimeter, fitting, eccentricity, concentricity, parallelism, perpendicularity, plus caliper, blob, contour and 19 grouped measurement operators
  - Calibration: chessboard / circle-grid calibration, pixel→mm applied globally (µm tolerances judged on both px and µm)
  - 3D: depth-to-point-cloud, plane fit, sphere/cylinder fit, ICP registration (decimated to ≤20k points)
  - Recognition: barcode / QR (ZXing, multiple symbologies), barcode quality (symbol contrast / modulation / multi-threshold robustness, reported as a *reference grade*), OCR (Tesseract, multi-line / multi-engine), OCV character verification (locates the offending character)
  - Judgement & statistics: judgement logic, SPC capability (Cp/Cpk/Pp/Ppk + recent-10 trend + per-piece history), multimodal anomaly detection (fusion D² with contribution attribution)
  - Deep learning: classification / object detection / similarity inference (ONNX, external YOLOv8 models importable)
- **Multimodal anomaly detection**: fuses dimensions, PLC values, OCR confidence and 3D deviations into one Mahalanobis distance against a good-part baseline (median + MAD robust scaling + shrunk covariance). It judges whether a part is anomalous *and* reports which source pulled it out. Missing modalities are reported as “—” instead of 0 (no fake OK).
- **Monitor wall (production watching)**: locator and AOI images side by side in an editable 1–6 × 1–8 array. In tray mode the cell label *is* the tray slot ID (A1/A2…) and images are picked by whole-token slot match (A1 never matches A10); a missing slot shows “not matched” instead of shifting the whole grid by one. Each cell can read the N-th newest file, a fixed file, or a live camera frame; double-click for full-size viewing (wheel zoom, drag pan).
- **Industrial communication**: PLC (Modbus TCP / RTU), OPC UA client, **OPC UA server** (supervisors can read verdicts / values / notes and write setpoints), MQTT, and free-form TCP / UDP / serial messaging — all with timeout, retry and disconnect state.
- **Automation workflow**: 39 node types (canvas → instance properties → run drawer), conditional branches, loops, variables and expressions, random offsets to mimic human operation, resumable batch runs, and per-run trace / event / result images / report.html archiving.
- **Production hardening**: failure-path logging, atomic writes via `SafeFile` (power loss cannot corrupt config), camera auto-reconnect, button-level permissions (engineer / operator) with an audit log, shift reports (hourly yield and takt), switchable result-image format (JPEG q90 by default).
- **Deep-learning training**: annotation page (labelimg-style visual editing + label pool), augmentation, YOLOv5 training, confusion matrix, ONNX export; sliding-window multi-object detection and face detection (YuNet preferred, Haar fallback).
- **UI**: five themes applied consistently, double-buffered rendering, custom WindowChrome title bar, all image annotations drawn through GDI+ so Chinese text stays sharp; MVVM boundaries enforced by a checker script.

## Tech Stack

| Category | Choice |
|---|---|
| Language / framework | C#, .NET 8 (net8.0-windows), WPF + MVVM |
| Image processing | OpenCvSharp (OpenCV 4.13) |
| OCR / barcode | Tesseract 5 (Chinese / English packs), ZXing.Net |
| Deep learning | ONNX Runtime (YOLOv5 / YOLOv8 etc.), YuNet / Haar face detection |
| Industrial comms | MQTTnet, OPC Foundation OPC UA (client + server, 1.4.372 LTS), self-implemented Modbus TCP/RTU |
| Imaging / export | Magick.NET, self-implemented XlsxWriter |
| Testing | xUnit (operator audit, node coverage, OPC UA server, monitor-wall picking & config regressions) |
| Engineering checks | `tools/check_mvvm_bindings.py`, `check_cn_putext.py`, `check_memory_leaks.py` |

## Directory Structure

```
VisionToolDemo/
├── VisionToolDemo/
│   ├── Vision/              # Core: operators (Tasks), workflow (Automation), devices (External)
│   │   ├── Fusion/          # Multimodal fusion judgement (pure logic, unit-testable)
│   │   ├── Monitor/         # Monitor-wall picking & tray slot IDs (pure logic)
│   │   ├── Production/      # Archiving, audit, shift reports, cleanup
│   │   └── Train/           # Deep-learning training
│   └── Wpf/                 # UI: views, view models, themes
├── VisionToolDemo.Tests/    # Unit tests
├── docs/                    # Usage guide, interface reference, MVVM rules, ops notes
├── tools/                   # Three engineering check scripts
├── test_models/             # Test models
└── test_workflows/          # Test workflows
```

## Quick Start

1. Requirements: Windows 10/11 (x64), .NET 8 SDK
2. Build:

```bash
dotnet build VisionToolDemo/VisionToolDemo.csproj -c Release
```

3. Run: `dotnet run --project VisionToolDemo/VisionToolDemo.csproj`, or open `VisionToolDemo/VisionToolDemo.csproj` and press F5
4. Unit tests (requires the WindowsDesktop runtime):

```bash
dotnet test VisionToolDemo.Tests/VisionToolDemo.Tests.csproj
```

5. Engineering checks (from the repository root):

```bash
python3 tools/check_mvvm_bindings.py && python3 tools/check_cn_putext.py && python3 tools/check_memory_leaks.py
```

6. Benchmarks (Windows only; artifacts under `BenchmarkDotNet.Artifacts`):

```bash
dotnet run --project VisionToolDemo.Benchmarks -c Release -- --filter *
```

7. CI: `.github/workflows/ci.yml` builds all three projects, runs the full test suite and the three static checks on a Windows runner.

## Documentation

- [Software Usage Guide](docs/软件使用说明.md) (Chinese) — field manual: all nine pages, tray-slot monitor wall, troubleshooting table, pre-go-live checklist
- [Interface Reference](docs/软件接口详细文档.md) (Chinese) — integration contract: operators, parameters, structured results, nodes, communication APIs, and the full table of 199 operators with 791 parameters
- [Production Operations Notes](docs/生产运维说明.md) (Chinese) — logging, atomic writes, resumable batches, camera self-healing, permissions and audit
- [MVVM Rules](docs/MVVM规范.md) (Chinese) — view / view-model boundaries and binding-check rules
- [Refactoring Roadmap](docs/重构路线图-参数强类型化与UI解耦.md) (Chinese) — batched plan, acceptance lines and risks for typed parameters and UI decoupling
- [Permission Manual Checklist](docs/权限人工核对清单.md) (Chinese)
- [Deep-Learning Usage Guide](docs/深度学习使用说明.md) (Chinese)
- [Object Tracking Guide](docs/目标跟踪说明.md) (Chinese)
- [Training Guide](docs/训练功能说明.md) (Chinese)

## Notes

- The bundled deep-learning models (e.g. YuNet face detection ONNX) are open-source; training and inference follow the ONNX standard, so you can swap in your own models (external YOLOv8 import verified).
- The project uses open-source, free, commercially-usable components (OpenCV, Tesseract, ONNX Runtime, MQTTnet, OPC Foundation, etc.) — no paid dependencies.
- Barcode quality grades are *reference grades*: UEC and FPD are not implemented, so they must not be used as a formal grading report.
- The monitor wall aligns cells by the tray slot ID embedded in file names. The built-in run archive names images `captures/node{id}_{nodeName}.jpg` and `final.png` without slot IDs — either add slot IDs to archived file names on your line, or point those cells at a fixed file / live camera frame.
