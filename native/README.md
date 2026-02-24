# 原生构建(FFmpeg / SDK)

本目录包含 **HeifEncoder 的原生依赖**：

- 用于 `HeifEncoder.NativeLib`(NativeAOT)静态链接的 *最小化 FFmpeg 静态库*
- 可选的 GPU 相关 SDK 头文件拉取/构建(NVENC headers / AMD AMF headers / Intel oneVPL)

> 重点：日常开发一般不需要每次重编 FFmpeg。

## 常用流程(推荐)

在 `HeifEncoder` 目录下运行：

- 首次/换机(只需一次)：`pwsh ./build_ffmpeg.ps1`
- 日常构建(只发布 NativeAOT + 构建托管项目)：`pwsh ./build.ps1`

兼容入口：`pwsh ./native/build.ps1` 仍可用，但它只是转发到根目录的 `build_ffmpeg.ps1`。

## FFmpeg 构建产物与用途

`build_ffmpeg.ps1` 的目标是生成静态库并落盘到：

- `native/build/ffmpeg-msvc-install/lib/avcodec.lib`
- `native/build/ffmpeg-msvc-install/lib/avutil.lib`
- `native/build/ffmpeg-msvc-install/lib/swscale.lib`

随后脚本会把它们复制到：

- `HeifEncoder.NativeLib/lib/`

`HeifEncoder.NativeLib`(NativeAOT)会在编译/链接阶段使用这些 `.lib`。

## GPU 支持(QSV / AMF)

`build_ffmpeg.ps1` 默认会尝试启用：

- Intel QSV(oneVPL)
- AMD AMF(仅头文件/SDK)

关闭开关：

- 关闭 QSV：`pwsh ./build_ffmpeg.ps1 -DisableQsv`
- 关闭 AMF：`pwsh ./build_ffmpeg.ps1 -DisableAmf`

说明：

- QSV：如果没找到 oneVPL，脚本会尝试从 `native/src/onevpl` 构建到 `native/build/onevpl-install`。
- AMF：如果没设置 `AMF_SDK_PATH`，脚本会尝试拉取到 `native/src/amf`(失败会报错，除非你显式关闭 AMF)。

## 参考脚本

- `native/scripts/get_sources.ps1`
   - 拉取 FFmpeg / nv-codec-headers 等源码到 `native/src/`

- `native/scripts/build_ffmpeg_msvc.ps1`
   - 用 MSVC 构建 FFmpeg 静态库(被根目录 `build_ffmpeg.ps1` 调用)

- `native/scripts/build_ffmpeg_mingw64.sh` + `native/scripts/build_ffmpeg_mingw64.md`
   - MSYS2/MinGW 方式构建 FFmpeg 静态库(可选/高级)
