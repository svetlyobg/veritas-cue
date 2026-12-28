# Third-Party Notices

`veritas-cue` is MIT licensed (see `LICENSE`). It incorporates or invokes the third-party components below.
Full texts of the Apache-2.0 and LGPL-2.1 licenses are in the `licenses/` folder; the MIT license text is at the end of this file.

## Included in the Release Package

| Component | License | Copyright / source |
|-----------|---------|--------------------|
| .NET 10 runtime, Windows Desktop runtime (WPF), Microsoft.Extensions.*, System.CommandLine | MIT | © .NET Foundation and Contributors, Microsoft Corporation — https://github.com/dotnet |
| Whisper.net, including the CPU and Vulkan runtime packages | MIT | © Sandro Hanea — https://github.com/sandrohanea/whisper.net |
| whisper.cpp / ggml (`whisper.dll`, `ggml-*.dll`, including the `ggml-vulkan` backend) | MIT | © The ggml authors — https://github.com/ggml-org/whisper.cpp |
| sherpa-onnx (`sherpa-onnx.dll`, `sherpa-onnx-c-api.dll`) | Apache-2.0 | © Xiaomi Corporation — https://github.com/k2-fsa/sherpa-onnx |
| ONNX Runtime (`onnxruntime.dll`, shipped with sherpa-onnx) | MIT | © Microsoft Corporation — https://github.com/microsoft/onnxruntime |
| OpenCvSharp4 (`OpenCvSharp.dll`, `OpenCvSharpExtern.dll`) | Apache-2.0 | © shimat — https://github.com/shimat/opencvsharp |
| OpenCV (inside `OpenCvSharpExtern.dll`) | Apache-2.0 | © OpenCV contributors — https://opencv.org/ |
| FFmpeg libraries (`opencv_videoio_ffmpeg*.dll`, the OpenCV video plugin) | LGPL-2.1-or-later | © FFmpeg developers — https://ffmpeg.org/, https://github.com/opencv/opencv_3rdparty |
| LibVLC and its plugins (`libvlc/win-x64/`) | LGPL-2.1-or-later (as published by VideoLAN) | © VideoLAN and VLC authors — https://code.videolan.org/videolan/vlc |
| LibVLCSharp, LibVLCSharp.WPF | LGPL-2.1-or-later | © VideoLAN — https://code.videolan.org/videolan/LibVLCSharp |
| NAudio | MIT | © Mark Heath — https://github.com/naudio/NAudio |
| MathNet.Numerics | MIT | © Math.NET Project — https://github.com/mathnet/mathnet-numerics |
| CommunityToolkit.Mvvm | MIT | © .NET Foundation and Contributors — https://github.com/CommunityToolkit/dotnet |
| WPF-UI | MIT | © Leszek Pomianowski and WPF UI Contributors — https://github.com/lepoco/wpfui |
| Serilog | Apache-2.0 | © Serilog Contributors — https://serilog.net/ |

The LGPL libraries are separate, dynamically loaded DLL files and can be replaced with compatible builds.
The Vulkan loader (`vulkan-1.dll`) comes with the graphics driver and is not included.
The CUDA runtime is not included.

## Downloaded by `setup.ps1` (Not Redistributed)

| Component | License | Source |
|-----------|---------|--------|
| FFmpeg / FFprobe (BtbN Windows GPL builds) | GPL-3.0 | https://github.com/BtbN/FFmpeg-Builds |
| yt-dlp | Unlicense | https://github.com/yt-dlp/yt-dlp |
| Deno | MIT | https://deno.com/ |
| Whisper GGML models | MIT | https://huggingface.co/ggerganov/whisper.cpp |
| YuNet face detection (`face_detection_yunet_2023mar.onnx`) | MIT, © Shiqi Yu | https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet |
| LBF facemark model (`lbfmodel.yaml`) | **No license stated by its source repository** | https://github.com/kurnianggoro/GSOC2017 |
| pyannote segmentation 3.0 (ONNX export) | MIT | https://huggingface.co/pyannote/segmentation-3.0 |
| WeSpeaker ResNet34, VoxCeleb (`wespeaker_en_voxceleb_resnet34.onnx`) | CC-BY-4.0 | https://github.com/wenet-e2e/wespeaker |
| NeMo TitaNet small (`nemo_en_titanet_small.onnx`) | See NVIDIA NeMo model terms | https://github.com/NVIDIA/NeMo |

## MIT License Text

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
