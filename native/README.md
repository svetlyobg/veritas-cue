# Optional Native Builds

In the MVP, all native libraries (`whisper.dll`, `OpenCvSharpExtern.dll`, `libvlc.dll`) are supplied by NuGet runtime packages and require no C++ toolchain.

This folder is reserved for optional custom native builds (Milestone 9), such as building `whisper.cpp` with `-DGGML_NATIVE=ON` or CUDA support via `native/whisper.cpp/build-whisper.ps1`.
