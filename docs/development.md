# 开发指南

写给接手的开发者和 AI Agent。读完这一页就能开始改；想知道某个做法的理由，看 [decisions.md](decisions.md)。

## 30 秒概览

- 这是一个 Unity 编辑器插件，没有代码会进到游戏里。上传模型时由 NDMF 调用，在**模型副本**上生成动画层。
- 输入是模型上的 `ShoeHeightConfig`：每双鞋低于地面多少毫米，哪双是主鞋。
- 输出是抬高了的骨架和视角球，加上 FX 层和 Base 层里几个 `ShoeHeight …` 动画层。
- 主鞋靠上传时的静态调整。其他鞋相当于一个由换鞋驱动的 Height 滑块：**正穿着的鞋 → 高度档位 → 身体和视角**。它自成一套，不需要动作插件。
- 最重要的未知数：**2.1.2 的客户端表现还没验证**，尤其是 VR 半身。改动画层之前，先看[待办](#待办)第一条。

## 搭环境

1. 用 VCC 或 ALCOM 新建一个 Avatar 项目（Unity 2022.3.22f1）。
2. 安装 Modular Avatar 1.17 以上，再安装 Av3 Emulator（`lyuma.av3emulator`，运行模式检查要用；没装时那部分代码自动不编译）。单元测试需要 Package Manager 里的 Test Framework。
3. 把仓库的 `Assets/ShoeHeightSync` 和 `Assets/ShoeHeightSync.Dev` 放进项目的 `Assets`。连同 `.meta` 一起放，里面的 ID 不能变。
4. 菜单 **Tools → 鞋底高度同步 开发 → 创建测试人偶**。得到一个方块人，带三套鞋（10、25、60 mm）和换装菜单，不需要任何模型。

开发时用过的版本：VRChat SDK 3.10.4、Modular Avatar 1.18.1、NDMF 1.14.4、Av3 Emulator 3.4.13。

## 代码地图

```
Assets/ShoeHeightSync/            安装包的全部内容
  Runtime/ShoeHeightConfig.cs     存在模型上的设置（鞋子列表、主鞋、菜单引用）。唯一的数据格式
  Editor/BuildPass.cs             NDMF 入口。校验、主鞋、FX 层（哪双鞋可见 → 第几档高度）
  Editor/Raise.cs                 Base 层：高度档位 → 抬高身体、视角跟上
  Editor/Footwear.cs              找脚骨、找鞋、量鞋底。Baker 负责烘焙网格
  Editor/OutfitState.cs           推算「穿上某件衣服时」哪些物体和形态键是开的（只读，不改场景）
  Editor/Setup.cs                 创建子对象、重新检测、找差异、菜单位置
  Editor/Preview.cs               对比图的渲染
  Editor/Window.cs                界面
  Editor/Ui.cs                    三语文案和本机语言偏好
  使用说明.md                      随安装包的简要说明
Assets/ShoeHeightSync.Dev/        只给开发用，不进安装包
  Editor/Mannequin.cs             用代码生成的测试人偶
  Editor/PlayProbe.cs             运行模式里自动换装并判断结果
  Editor/Batch.cs                 不开窗口运行上面的检查，给脚本和 Agent 用
  Editor/Fingerprint.cs           把其他工具的动画层写成文字，用来核对装不装本插件都一样
  Tests/ShoeHeightTests.cs        单元测试
tools/pack.py                     不开 Unity 就能打出 .unitypackage
```

## 一次上传里发生了什么

```mermaid
flowchart TD
  A["Resolving 阶段，在 Modular Avatar 之前<br/>BuildPass.Verify"] --> B["和场景里的设置比对，有变化就提醒"]
  B --> C["StandOnMainShoe：放一个 MA Floor Adjuster<br/>骨架和视角球抬高到主鞋的高度"]
  C --> D["登记两个本地参数<br/>Level / Align"]
  D --> E["MA、VRCFury 等处理完换装"]
  E --> F["Optimizing 阶段，在 AAO 之前<br/>BuildPass.Execute"]
  F --> G["Builder.Visibility：找出控制每双鞋显隐的曲线<br/>复制成动画参数"]
  G --> H["LevelLayer（FX）：可见的鞋里最高的一双 → Level"]
  H --> I["Raise.Install（Base）：Level → 身体和视角<br/>Raise.Listen：其他工具放下视角时告诉我们"]
  I --> J["删掉 ShoeHeightConfig"]
```

必须在 MA 和 VRCFury 之后：那时换装的动画才齐全。必须在 AAO 之前：它会合并物体和动画。

## 参数

所有名字都以 `ShoeHeightSync` 开头。只有开关本身同步，占 1 bit。

| 参数 | 类型 | 谁写 | 含义 |
|---|---|---|---|
| `ShoeHeightSync` | Bool，同步 | 菜单 | 总开关 |
| `/Level` | Int，本地 | FX `ShoeHeight Apply` | 高度档位，0 = 主鞋高度。相当于 Height 滑块的值 |
| `/Align` | Int，本地 | Base 层里的状态，以及其他工具的状态（`Listen` 加的消息） | 请求把视角对到身体的头上。0 = 没有，1 = 现在，2 = 其他工具刚放下视角，等它收尾 |
| `/OnN`、`/ShoeN`、`/Ready`、`/One`、`/Worn`、`/StableShoe` | Float，FX 内部 | 动画曲线 | 可见性和稳定候选 |
| `/Count`、`/Clock` | Base 内部 | `ShoeHeight View` | 这次已经对了几次，以及给空状态一个长度 |

`Level` 和 `Align` 需要跨控制器传值，所以登记为不同步的表情参数。

## 游戏里的动画层

**FX**：`ShoeHeight Signals` 在加载 0.5 秒后读取显隐。`ShoeHeight Level` 选择最高的可见鞋，候选稳定约 150 ms 后，`ShoeHeight Apply` 才切换高度或缩放物体。有可用的缩放补偿且 `TrackingType` 大于 3 时，走全身追踪分支，`Level` 为 0。

**Base**（`Raise.cs`）最后的三层，不管有几双鞋都是这三层：

```mermaid
flowchart LR
  L["Level<br/>换鞋"] --> B["Body<br/>加上鞋的高度<br/>没有任何判断"]
  B -- "Align = 1" --> V["View<br/>把视角对到头上一次<br/>然后停手"]
  S["Stance<br/>桌面站、蹲、趴<br/>离开座位"] -- "Align = 1 或 2" --> V
  O["其他工具退出姿势空间的状态"] -- "Align = 2" --> V
```

- `ShoeHeight Body`：加法层，每档高度一个状态，只有 `RootT.y`，过渡 0.12 秒。所有人都运行。
- `ShoeHeight Stance`：5 个状态。桌面上视角要跟着人蹲下、趴下、站起来；VR 里头显自己会动，不用管。人离开座位时，座位会放下视角。
- `ShoeHeight View`：13 个状态，只有本人运行。
  - 穿过其他鞋之前停在 `As uploaded`，什么都不做。之后停在 `Aligned`，等 `Align`。
  - 对视角的过程是 `Follow` → `Follow A` ⇄ `Follow B` → `Arrived`：连续进入姿势空间，VR 10 次（约 0.2 秒），桌面 60 次（约 1.2 秒，盖过从站到趴的过渡）。这期间髋部听动画，`Arrived` 还给追踪。走路时到 `Arrived walking`，停下后再对一次。
  - 现在不能对时到 `Not now`：AFK、VR 里蹲着趴着、全身追踪。可以了就到 `Let them finish` 等 1.2 秒，等别人的动作淡出，再对。
  - VR 里对的途中突然不再站直，到 `Taken back` 退回去，见[决策记录](decisions.md#vr-里进入姿势空间时发生了什么推断)。
  - VR 里回到主鞋并对好之后，回到 `As uploaded`。

## 不能破坏的规则

改之前先看这里。每一条都对应踩过的坑，或者用户明确的要求。

1. **场景里的模型不能被改动**。只新增 `ShoeHeightSync` 配置及开关；旧名称迁移需要用户主动点击，其他一切只在构建副本里做。
2. **不要把缩放骨架当成主要做法**。用户用过 1.0 后明确否定了它。
3. **换鞋不能改变姿势**，也不能因为 `Upright` 变了就重新对视角。VR 里 `Upright` 只能决定「现在能不能对」。蹲、坐、趴或头显被调低时不要进入姿势空间：当时的高度会被当成站立高度。
   接管髋部后，每一条离开的路都要还给追踪。
4. **加法动画必须带至少一条肌肉曲线**，否则 Unity 忽略它的 `RootT.y`，人物不会升高。现在用的是值为 0 的 `Spine Front-Back`。
5. **不能干扰其他工具**。Base 层里只做两种事：加一个高度，进入姿势空间。不播放姿势，不退出姿势空间（`Taken back` 收回自己刚做的那一次除外），不读其他工具的参数，不改它们的状态。`Listen` 的消息只写我们自己的参数。单元测试 `Everything_of_other_tools_is_built_as_without_this_one` 会逐字核对。
6. **只动画物体开关，不动画约束的权重**。VRChat 的镜子副本不复制约束设置。
7. **清楚地区分本人和所有人**：`View` 层只在 `IsLocal` 时运行，`Align` 只在本地写；`Level` 和 `Body` 在所有客户端运行。
8. **不要改 `.meta` 里的 ID，也不要改 `ShoeHeightConfig` 的字段名**。改了之后，旧模型上的设置会丢失。新字段要有合理的默认值，让旧设置能直接升级。
9. **参数类型可能被别的工具改掉**。写转换条件要用 `When.Is / Above / Below`，不要直接写 `AnimatorCondition`。
10. **同步参数很贵**，总共只有 256 bit。新功能优先用本地参数。
11. **先做减法**。发现问题时先想能不能改掉原因，不要再加一条判断。2.1.2-beta.1 每个问题加一条，最后没人看得懂，只好[重新设计](decisions.md#212-重新设计由换鞋驱动的-height)。没有客户端证据的情况不加分支。

## 测试

改完按顺序做，前两步不需要 VRChat。

### 1. 单元测试

Unity 里打开 **Window → General → Test Runner → EditMode**，运行 `ShoeHeightSync.Tests`。命令行（先关掉编辑器）：

```
Unity.exe -batchmode -projectPath <项目> -runTests -testPlatform EditMode -assemblyNames ShoeHeightSync.Tests -testResults results.xml -logFile unity.log
```

覆盖测量、重新检测、构建结果、每档高度是否精确，以及「换鞋不改变姿势」「其他工具的动画层和不装本插件时逐字相同」「我们的层只做谁都不会介意的事」「VR 只在站直不动时移动视角」「髋部一定会还给追踪」。

### 2. 运行模式检查

单元测试里参数驱动和追踪控制不会执行，所以改了 `Raise.cs` 一定要做这一步。需要 Av3 Emulator。

1. 创建测试人偶，用工具检测一次鞋子。
2. 在场景里建一个空物体，加上 `LyumaAv3Emulator` 组件，进入 Play。
3. 菜单 **Tools → 鞋底高度同步 开发 → 运行模式：逐套换装并记录**，桌面和 VR 半身各跑一次。每次一到两分钟，结果在 Console 和 `Library/ShoeHeightSync/probe.txt`，最后一行是 `PASS` 或 `FAIL`。

每一步都问同样几件事：身体有没有抬到鞋的高度，视角在不在看到的头上，髋部还了没有，是不是一次就对好，姿势变了没有。步骤包括逐套换鞋、低头、蹲、趴、走路、AFK 时用 OVRAS 调高、坐座位、表情动作、切换全身追踪、开关本插件。

测试人偶可以带一个模拟的姿势工具：每个姿势结束都退出姿势空间，能播放坐姿，能像 Height 滑块那样抬高并移动视角。真实模型常有这种工具，没有它时，检查会漏掉「姿势结束后视角丢失」这类问题。也要在不带它的人偶上跑（`alone`），因为本插件必须能单独使用。

模拟器移动视角时不看头显在哪里，VRChat 很可能会看。所以检查把视角算成「跟着头显走」，并且让头显按真人的速度移动。`Upright` 在姿势空间里怎么读没有文档，VR 的步骤因此跑两遍，两种读法各一遍，见[决策记录](decisions.md#vr-里进入姿势空间时发生了什么推断)。

固定步骤抓不到时间上碰巧的问题。改了 `Raise.cs` 之后，再跑几组随机事件（`storm`）：连续 12 轮，每轮乱按 4 秒（换鞋、蹲、走、坐、AFK、表情动作、姿势工具、开关、追踪模式），停下 3.5 秒后再换一次鞋，核对结果。`storm2`、`storm3` 等是另外的顺序。同一个数字每次都一样，可以重现。

也可以不开窗口，一条命令跑完上面三步。结果在 `Library/ShoeHeightSync/probe.txt`。退出码 0 是通过，1 是失败，2 是没跑起来。**不要加 `-quit`**，它会自己退出：

```
Unity.exe -batchmode -projectPath <项目> -executeMethod ShoeHeightSync.Dev.Batch.Probe -shoeProbe vr -logFile probe.log
```

`-shoeProbe` 后面用连字符连接要检查的内容：`vr` 或 `desktop`；加 `alone` 是不带姿势工具；加 `storm`、`storm2` 等是随机事件。例如 `desktop-alone`、`vr-storm3`。每种约一分钟，可以在几份项目副本里同时跑。发布前至少跑 `vr`、`desktop`、`vr-alone`、`desktop-alone` 和几组 `storm`。

建议在只装了必要插件的干净项目里跑。构建时会执行项目里所有的 NDMF 插件，有的插件在无界面模式下会报错并中断构建（例如 Light Limit Changer）。

换成真实模型时，用代码调用。第一项必须是主鞋，毫米数是和主鞋的差：

```csharp
ShoeHeightSync.Dev.PlayProbe.Run("模型物体名", "换装参数名", false, (0, "主鞋", 0f), (1, "靴子", 15f));
```

`Run` 的第三个参数是是否模拟 VR 半身。真实模型两种都要跑。模型上有姿势工具时，用另一个 `Run`，把它的参数名写进 `PlayProbe.Tool`。

输出中：

- `level`：高度档位。`hips`：身体比主鞋高多少。`mirror`：镜像副本的高度。
- `eyes`：看到的眼睛比上传的视角球高多少。`view`：视角实际在哪里。站直时两者应该一样。
- 主鞋的 `eyes` 不是 0，因为站立待机动画里头的位置和视角球差一点，见[决策记录](decisions.md#21-换鞋不再摆姿势)。
- `loops`：这一步对了几次视角。换一次鞋应该是 1。VR 里蹲下、站起来没有换鞋时应该是 0。
- `dip`：身体超出新旧高度范围多少，也就是抖动。`turn`：姿势转了多少度。只在单纯换鞋的步骤里判断，都应该是 0。
- `HIPS NOT GIVEN BACK`：髋部最后是本插件拿走的，没有归还。连头和手一起拿走的是别的动画层，不算。有的模型自带的坐座位控制器在模拟器里就会这样，不装本插件也一样。
- `-` 表示这一步不判断。失败的步骤上方会打印各参数的变化时间线。

### 3. 客户端检查

模拟器没有 VRChat 的 IK，视角移动只有客户端能证明。按[教程第 5 节](tutorial.md#5-进游戏检查)逐项看，桌面、半身、全身各一遍，并请另一个人看。

## 打包和发布

1. 在 `CHANGELOG.md` 顶部加上新版本。
2. 提交并推送。
3. 打包并发布：

```
python tools/pack.py 2.2.0
gh release create v2.2.0 dist/ShoeHeightSync-2.2.0.unitypackage --title "v2.2.0" --notes "……"
```

安装包文件名只用英文，GitHub 会去掉附件名里的中文。

发布前在一个干净项目里导入一次，确认能编译；再覆盖导入到装过旧版的项目，确认鞋子设置还在。

## 想改某个功能，从哪里下手

| 想改 | 看这里 |
|---|---|
| 换鞋时升降的快慢 | `Raise.cs` 的 `Blend`，以及 `BuildPass.cs` 的候选稳定计时 |
| 什么时候可以移动视角 | `Raise.cs` 的 `ViewLayer`，以及 `Upstanding`、`Finishing` 等常数 |
| 什么时候需要移动视角 | `Raise.cs` 里写 `Align` 的地方：`BodyLayer`、`StanceLayer`、`Listen` |
| 连续进入姿势空间几次 | `Raise.cs` 的 `Calls`、`DesktopCalls` |
| 有的鞋识别不到 | `Footwear.cs` 的 `ShoeName`、`LegwearName` 正则，以及 `Scan` |
| 鞋底高度测得不准 | `Footwear.cs` 的 `SoleY`：只取脚骨权重过半、并且在脚附近的顶点 |
| 预览里衣服状态不对 | `OutfitState.cs`。目前只理解 MA 的换装，其他方式退回到「把父物体都打开」 |
| 支持新的换装方式 | 多半不用改。`Builder.Signal` 读的是最终动画曲线，只要是物体开关就行 |
| 界面、文案 | `Window.cs` 和 `Ui.cs`；构建时的提示由 `BuildPass.cs` 的 `Report` 输出 |
| 全身追踪的缩放补足 | `BuildPass.Install` 里的 `sizes`，`LevelLayer` 里的 `split` |

## 已知限制

这些是为了保持简单而接受的，不是漏掉的：

- **VR 里头显一直低于站立高度的 97%**（低头、坐着玩而 OVRAS 没有调到完全站直）：身体会抬高，视角不动，直到站直一次。
- **播放表情动作、跳舞时换鞋**：身体由 Action 层控制，不会抬高；视角可能对到动作里的头上。结束后换到另一双鞋再换回来就好，桌面按一次 C 也行。开关关掉再打开只对主鞋以外的鞋有效：主鞋和关闭都是 0 档，不会发出请求。各种舞蹈用的参数都不一样，没有统一的办法知道它在播放。
- **SteamVR 菜单打开不到 3 秒就关掉，接着马上换鞋**：结果同上。有的姿势工具的 AFK 姿势要播满约 3 秒才会停，而这时 AFK 已经结束了。
- **头显被调到比站立更高**：`Upright` 最大是 1，认不出来。这时换鞋，视角预计会回到站立高度。
- **切换坐姿/站姿游玩、缩放模型**：如果 VRChat 因此清掉姿势空间，插件不会知道，要再换一次鞋。
- **其他工具正锁着髋部，头显又在站立高度时换鞋**：对完视角后髋部会还给追踪，那个锁就松开了。
- **其他工具放下视角之后**，VR 里要等 1.2 秒才重新对齐，这期间视角在主鞋的高度。有的姿势工具自己接管蹲姿，每次站起来都会放下视角。2.1 的办法是去掉它的退出，但那样就改动了别人的动画层。
- **上身前倾的姿势里，抬高会少一些**：VRChat 自带的蹲姿约一半，趴着约四分之一。见[决策记录](decisions.md#212-重新设计由换鞋驱动的-height)。

## 待办

按重要性排列。

1. **2.1.2 的客户端实测**。先确认 VR 方案依赖的推断，30 秒就够，不需要本插件：VR 半身，用姿势工具的一个坐姿或蹲姿，Height 大于 0；用 OVRAS 把自己调高约 20 cm，视角会跟着升高；再轻轻动一下 Height。
   - 视角跳回约 20 cm：推断成立，进入姿势空间时头显被当成姿势的头部
   - 视角只按 Height 变化：推断不成立，「站直才移动」可以放宽

   然后用本插件确认：
   - 换鞋时视角是否平滑跟上，膝盖有没有弯
   - 平时站着，调试菜单里的 `Upright` 够不够 0.97，也就是视角能不能跟上
   - 蹲着换鞋、头显被 OVRAS 调低时换鞋，站直后视角是否补上，调好的高度有没有被清掉
   - 头显偏低时换鞋，再打开 SteamVR 菜单用 OVRAS 调高，关掉菜单后视角是否正确
   - 用姿势工具的姿势和 Height 时换鞋，退出姿势后视角是否正确
   - 蹲下、趴下再站起来，切换坐姿/站姿，都没有换鞋时，身体和视角是否完全不动（有自己接管蹲姿的姿势工具时，站起来约 1.5 秒后视角会对回来一次）
   - 蹲姿里只抬高一半，看起来能不能接受
   - 远端玩家看到的脚是否贴地
2. **跳舞时按主鞋高度站立**。Action 层会盖住 Base 层的抬高。可以考虑在 Action 的状态上也加偏移，但要小心和舞蹈自带的位移叠加，也不能改动其他工具的状态。
3. **全身追踪**。等 VRChat 修复姿势空间，就可以去掉缩放补足：删掉 `split` 分支即可。
4. **其他鞋的视角带着待机动画的偏差**（数值见决策记录）。身体和视角彼此一致，只是和主鞋相比差这么多。要消除它就得在移动视角时改变姿势或身体高度，那正是 2.0 抖动的原因，所以除非找到不影响外观的办法，否则不要动。
5. **预览读取 VRCFury 的换装状态**，这样有形态键联动的鞋会量得更准。
6. **VPM 仓库**，让 VCC 可以直接安装和更新。

如果客户端实测证明移动视角不可靠，最稳的替代方案是：每种鞋高各上传一个模型，每个模型都用主鞋的静态做法。代价是换鞋等于换模型。
