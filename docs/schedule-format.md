# 计划规则格式（schedule-format.md）

设置窗"计划规则"页编辑的内容最终存储为配置中的 `schedule` 节（`config.dat` 内 AES-GCM 加密的 JSON 片段），结构如下：

```json
"schedule": {
  "rules": [
    {
      "name": "工作日白天",
      "enabled": true,
      "priority": 10,
      "weekdays": ["Mon", "Tue", "Wed", "Thu", "Fri"],
      "dates": ["2026-12-20", "2026-12-25..2026-12-31"],
      "windows": [{ "from": "09:00", "to": "18:00" }],
      "monitors": ["primary"],
      "audio": { "system": true, "mic": false }
    }
  ],
  "exceptions": [
    { "dates": ["2026-10-01"], "note": "节假日" }
  ],
  "idle": { "pauseAfterMin": 3 },
  "manual": {
    "hotkey": "Ctrl+Alt+Shift+F10",
    "defaultMonitors": ["primary"],
    "defaultAudio": { "system": true, "mic": true }
  }
}
```

## 字段说明

| 字段 | 说明 |
|---|---|
| `weekdays` | 周几生效；空数组 = 不限 |
| `dates` | 具体日期或范围（`YYYY-MM-DD..YYYY-MM-DD`）；空 = 不限 |
| `windows[].from/to` | 每日时间段；`from > to` 视为跨午夜（如 22:00→06:00） |
| `monitors` | `primary` 或显示器设备路径（设置页枚举勾选）；多显示器取并集，每屏一条视频轨 |
| `priority` | 多规则同时活跃时：监视器并集、音频取优先级最高规则的配置 |
| `exceptions[].dates` | 整日不录，优先级最高 |
| `idle.pauseAfterMin` | 键鼠空闲 N 分钟暂停录制；0 = 禁用 |

## 求值优先级

```
例外日期（整日禁录） > 手动强开/强停 > 具体日期规则 > 星期规则
```

示例：周五 15:00 同时命中"工作日白天"（星期规则）与"12月冲刺"（dates 含 12 月），两者都生效 → 监视器取并集、音频取 priority 高者。

## 时间语义

- 全部使用**本机时区**的本地时间；DST 切换、系统时间调整、睡眠恢复后调度器立即重新求值
- 状态翻转时刻对齐到分钟
