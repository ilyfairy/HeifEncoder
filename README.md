# HeifEncoder

一个 HEIF 的 GPU 编码器

现在只支持 HEIC  

支持的硬件编码器: 
- NVIDIA：NVENC
- Intel：QSV
- AMD：AMF

## 解决方案结构

- `HeifEncoder.NativeLib`(net10.0，NativeAOT)
	- 生成原生 `HeifEncoder.dll`
	- `publish.ps1` 会 publish 并把 DLL 复制到 `HeifEncoder.Managed`

- `HeifEncoder.Managed`(netstandard2.0)
	- 托管封装代码(包含 `HeifEncoder.cs`)
	- 原生 DLL 放在 `HeifEncoder.Managed/native/win-x64/HeifEncoder.dll`

- `HeifEncoder.Demo`
	- 引用 `HeifEncoder.Managed`
	- 运行时加载原生 `HeifEncoder.dll`

## 构建

首次构建(需要本机具备 VS C++ 工具链、git、cmake 等)：
- `pwsh ./build_ffmpeg.ps1`
	- 拉取第三方源码到 `native/src/`
	- 编译 FFmpeg + libjpeg-turbo
	- 把需要的 `.lib` 复制到 `HeifEncoder.NativeLib/lib/`

增量构建：
- `pwsh ./build.ps1`
	- publish NativeAOT 的 `HeifEncoder.dll`
	- 构建托管项目与 Demo


说明：
- `native/build/`、`native/src/`、`HeifEncoder.NativeLib/lib/` 是构建缓存，会忽略提交
- `build_ffmpeg.ps1` 默认启用 NVENC + AMF + QSV(除非显式关闭)
- `build.ps1` 不会重新编译 FFmpeg；它只负责 publish `HeifEncoder.NativeLib` 并构建解决方案


## 运行 Demo

Demo 需要机器上存在可用的硬件 HEVC 编码器：

- NVENC：`dotnet run --project HeifEncoder.Demo/HeifEncoder.Demo.csproj -c Release -- --encoder nvenc`
- QSV：`dotnet run --project HeifEncoder.Demo/HeifEncoder.Demo.csproj -c Release -- --encoder qsv`
- AMF：`dotnet run --project HeifEncoder.Demo/HeifEncoder.Demo.csproj -c Release -- --encoder amf`
