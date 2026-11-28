# Core/Database — 照片缓存数据库

> 模块内手册。批量索引、单图懒加载与清库流程见 [architecture.md](../../../Design/architecture.md) §5；
> 三表字段见 [§5.4 AI 特征提取与持久化](../../../Design/architecture.md#54-ai-特征提取与持久化dinocv-索引)。

`namespace PhotoViewer.Core.Database`

`PhotoDatabase.Initialize(databasePath)` 可在首次使用前指定独立测试路径；生产默认使用标准数据目录下的 `photos.db`，初始化后禁止更换路径。

| 文件 | 职责 |
|---|---|
| [PhotoDatabase.cs](PhotoDatabase.cs) | SQLite 门面：`photos` 身份/EXIF/评分/CV、`photo_features` CLS、`photo_patches` patch。 |
| [PhotoFingerprint.cs](PhotoFingerprint.cs) | 文件名 + 拍摄时间 + 亚秒毫秒的规范化 SHA1；同次曝光多格式同指纹。 |

**连接纪律**：`journal_mode=WAL` 是库级持久设置，只在 `Initialize` / `DeleteDatabaseAsync` 的单连接上写一次；
每条连接只设 `PRAGMA synchronous=NORMAL; foreign_keys=ON;`。禁止在每条新连接上写 `journal_mode`：并发连接会互相抢库锁
（`SQLITE_BUSY` 重试），大图库里表现为面板/索引长时间卡死。`FindSimilarAsync` 等批量读受连接池上限约束，调用方必须自带并发度上限。

启动时检测旧 schema（`feature_vector` / `heatmap` 列残留，或缺 `cv_image_width/height`，或缺 `focal_length`）自动删库重建。
