# InfernumMPFix (Infernum Multiplayer Sync Fix)

面向 **tModLoader 1.4.4** 独立服务端多人联机（Calamity + InfernumMode + CalamityHunt / Infernal Eclipse of Ragnarok 整合包）的超轻量、微创双端联机同步修复模组。

- **Mod 名称**：Infernum Multiplayer Sync Fix (`InfernumMPFix`)
- **作者**：`NOVAHERO233`
- **版本**：`1.0.2`
- **适用端**：双端（`side = Both`，服务端与客户端均需启用，联机自动同步）
- **体积**：仅 ~14 KB，**不注册任何物品 / NPC / 图格 / 弹幕**，零玩法与数值改动

---

## 直接安装使用

仓库根目录已附带编译好的 [`InfernumMPFix.tmod`](./InfernumMPFix.tmod)：

1. 下载 `InfernumMPFix.tmod`。
2. 放入独立服务端与客户端的 `Mods` 目录（服务端开启后，客户端进服会自动同步）。
3. 服务端启动日志出现以下一行即表示全部修复生效：
   ```text
   [InfernumMPFix] Loaded (CryogenILPatches=2, StartRainHook=True, StopRainHook=True, StopSandstormHook=True, CalamityHuntLoadFixes=2).
   ```

---

## 修复内容

### 1. 修复炼狱模式（InfernumMode）联机极地之灵（Cryogen）5 帧卡顿
- **根因**：`CryogenBehaviorOverride.PreAI` 在独立服务端每刻同时调用 `Utilities.StartRain(..., worldSync: true)` 与 `CalamityWorld.StopRain(..., worldSync: true)`，导致服务端以 **120 包/秒** 向所有客机狂发全量 `MessageID.WorldData (7)`，触发客户端每帧重复重算天气/光照/世界状态。
- **修复**：对 `CryogenBehaviorOverride.PreAI` 执行 2 处原地 IL 微创补丁，将重复天气同步参数由 `true` 改为 `false`，并保留暴雪视觉与全部 Boss AI 机制完全不变。

### 2. 修复炼狱其他 Boss 与子世界的每刻冗余 `WorldData (7)` 刷包
- 对 `InfernumMode.Utilities.StartRain`、`CalamityMod.World.CalamityWorld.StopRain` 与 `Terraria.GameContent.Events.Sandstorm.StopSandstorm` 增加独立服务端状态守卫与 `30 tick` 冷却，消除 `LostColosseum.ManageSandstorm()` 等在无状态变化时每刻广播 `WorldData (7)` 的风暴（覆盖 AquaticScourge、Yharon、Providence、MoonLord、CalamitasShadow、OldDuke、StormWeaver 等 Boss）。

### 3. 修复 `CalamityHunt`（旧神之猎）加载期随机 `ItemID` 错位（魔法储存变占位符 / 魔杖错乱）
- **根因**：`CalamityHunt` 的 `FissionFlayer`（`1/222` 概率）与 `StrangeManPortrait`（`1/1000` 概率）在 `IsLoadingEnabled` 中调用非同步随机数 `Main.rand.NextBool(...)`。一旦服务端与客户端掷骰子结果不同，排在 `CalamityHunt` 之后的所有 Mod 物品 ID 会整体偏移 `+1`，导致联机时魔法储存物品批量变样或变成占位符（`BaseErrorDummyItem`），且更好体验魔杖等 Mod 物品出现反序列化 `Read underflow`。
- **修复**：通过 `sortAfter = CalamityMod` 与 `sortBefore = CalamityHunt` 在 `CalamityHunt.Autoload()` 执行前将上述两个彩蛋物品的 `IsLoadingEnabled` 固定返回 `false`，保证服务端与所有客户端物品 ID 表 100% 确定一致。

---

## 从源码构建

1. 安装 **.NET 8 SDK** 与 **Terraria + tModLoader 1.4.4**。
2. 执行构建命令：
   ```powershell
   & "D:\SteamLibrary\steamapps\common\tModLoader\dotnet\dotnet.exe" "D:\SteamLibrary\steamapps\common\tModLoader\tModLoader.dll" -build "D:\mod 开发\InfernumMPFix"
   ```
