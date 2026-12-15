# Magnetic Lasso runtime

Sindri calls OpenCV 4.13.0 IntelligentScissorsMB through the native OpenCvSharp exports. The bundled x64 DLL comes from the signed NuGet package [OpenCvSharp4.runtime.win.slim 4.13.0.20260627](https://www.nuget.org/packages/OpenCvSharp4.runtime.win.slim/4.13.0.20260627), repository revision `b161e7e012f5101f6d5dc68a835c59db6cc88b18`. Its OpenCV build reports revision `fe38fc6`. The unmodified DLL SHA-256 is `1FA122BDB8E94175E7719FB8AA8F2AB211268A756F5D0C7A13C710ED79AE30CD`.

- OpenCV and OpenCvSharp are distributed under their respective Apache 2.0 notices in this directory.
- The [notices](notices/) directory contains the linked codec, Intel IPPICV and ITT, OpenEXR, and protobuf license texts, plus notices for the OpenCL and FlatBuffers headers from the OpenCV build.
- The standard Microsoft Visual C++ x64 Redistributable is required on Windows systems that lack the runtime. Install it from [Microsoft](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist).
- Keep this directory with the checkout or extracted Sindri distribution. The editor loads the library when Magnetic Lasso is first used.
