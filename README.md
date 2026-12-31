# 观影助手 (ViewMate)

[![License: AGPL v3](https://img.shields.io/badge/License-AGPL_v3-blue.svg)](https://www.gnu.org/licenses/agpl-3.0)

Emby 媒体服务器插件，提供中文媒体搜索、片头片尾跳过、STRM 媒体信息探测等增强功能。

适配 Emby **4.9.5.0 / 4.10.0.9 / 4.10.0.40 / 4.10.1.0 / 4.10.2.0**，支持 **amd64 / arm64 / Windows**。

## 安装与使用

### 要求

- Emby **4.9.5.0+**（.NET 6）
- 部署文件：`ViewMate.dll`、`TinyPinyin.dll`

### 全新安装

1. 打开 [Releases](https://github.com/ccwssy/ViewMate/releases/latest)，下载 `ViewMate.dll` 和 `TinyPinyin.dll`
2. 停止 Emby
3. 将两个 DLL 放入 Emby 插件目录（Docker 默认 `/config/plugins/`）
4. 启动 Emby
5. 打开 Emby 控制台 → 插件 → 观影助手

```bash
docker cp ViewMate.dll embyserver:/config/plugins/
docker cp TinyPinyin.dll embyserver:/config/plugins/
docker stop embyserver
docker start embyserver
```

启动日志出现 `Loading ViewMate, Version=...` 即加载成功。

### 升级安装

停止 Emby → 用新版两个 DLL 覆盖插件目录 → 启动 Emby。

> 替换 DLL 后需重启 Emby；请使用停止后再启动，不要使用 `docker restart`。

### 使用

在「观影助手」配置页顶部切换模块标签页：总览、拼音搜索、片头尾跳过、STRM 媒体信息、关于。按需开启功能或修改参数后点击「保存」。

## 功能

### 总览

![总览](assets/screenshots/overview.png)

展示各功能模块的启用状态与配置入口。

### 拼音搜索

![拼音搜索](assets/screenshots/pinyin.png)

- 拼音搜索与中文子串搜索，支持新入库的中文媒体自动生成拼音索引
- 拼音排序名：中文媒体的排序名按拼音首字母生成，按 A-Z 排序
- 多音字校正：可在设置页编辑 `pinyin-overrides.json`，按词组校正读音

### 片头尾跳过

![片头尾跳过](assets/screenshots/introskip.png)

- 播放时拖动进度条跳过片头，自动写入 Emby IntroSkip 标记
- 漏集补打：检测同季缺少片头片尾标记的剧集并自动补打
- 社区数据增强：从 TheIntroDB / IntroDB 获取片头片尾数据，并可共享本地检测结果
- 手动标记校正、自动补打与社区数据配置

### STRM 媒体信息

![STRM 媒体信息](assets/screenshots/strm.png)

- 探测 `.strm` 条目的真实媒体信息并写入 Emby
- 新入库自动探测、每日定时补全、立即补全、强制重探、停止补全
- 失效 STRM 清理：默认关闭，仅清理已确认失效的条目

### 关于

![关于](assets/screenshots/about.png)

- 自动版本检查：启动后及每 24 小时检查 GitHub 最新版本
- 可在关于页立即检查更新；检测到新版本后支持「现在升级」（下载并替换插件后自动重启 Emby 生效）
- 显示当前版本、仓库、许可证与上游信息
