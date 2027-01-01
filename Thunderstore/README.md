# SULFUR Together

Co-op multiplayer for **SULFUR**.

**Language:** **English** · [简体中文](#简体中文) · [日本語](#日本語)

> **Version 1.15.0.** Built for **SULFUR 1.1.2** and won't run on 1.0.x. If you're still on SULFUR 1.0.7, stay on 1.13.0 (or 1.4.1 for 0.19.9). Back up your saves, and make sure everyone runs the same version of the game and of the mod.

---

## English

**SULFUR Together** lets you play SULFUR co-op. Explore the same procedurally generated levels, fight enemies together, revive downed teammates, see each other's weapons and attacks, break objects in the world, and drop items for each other.

You connect **inside the game** now — there is a built-in menu for hosting and joining over **Direct IP** or **Steam**. No config-file editing.

### ⚠️ Before you play

SULFUR Together is out of Public Beta: the whole co-op run plays from start to finish. It is still multiplayer built on top of a single-player game, so some rough edges remain — see *Known issues* below.

- **Back up your save files** before playing.
- Every player must use the **same version of SULFUR** and the **same version of SULFUR Together**.
- If something breaks, please report it (see *Feedback & bug reports*).

### Requirements

- **SULFUR** (Steam)
- **BepInEx 5** — installed automatically as a dependency
- **SULFUR Native UI Lib 0.11.0** — installed automatically as a dependency. It powers the in-game connect menu, notifications, and translations.

You do **not** have to install these by hand if you use a mod manager (below).

### How to install (recommended: Gale)

**Gale** is a free, beginner-friendly mod manager. If you have never modded a game before, use this.

1. Download **Gale** from its official page: **https://github.com/Kesomannen/gale** — open the **Releases** section and grab the latest installer for your system.
2. Install and open Gale. When it asks which game to manage, choose **SULFUR**.
3. Open the **Browse mods** tab and search for **SULFUR Together**.
4. Click **Install**. Gale automatically pulls in everything it needs (BepInEx and SULFUR Native UI Lib) — you do not need to install those separately.
5. Press the **Launch game (modded)** button inside Gale. The first launch takes a little longer while BepInEx sets itself up.
6. Every player who wants to join must do the same steps and install the **same version**.

That's it — you're ready to host or join from inside the game.

<details>
<summary>Manual install (advanced, without a mod manager)</summary>

1. Install **BepInEx 5** for SULFUR.
2. Download **SULFUR Native UI Lib** and **SULFUR Together** from Thunderstore.
3. Put `SULFUR Together.dll`, `LiteNetLib.dll`, and the `lang` folder into `BepInEx/plugins/SULFUR Together/`, and install the UI Lib into its own `BepInEx/plugins/` folder the same way.
4. Launch the game.

</details>

### How to connect

Co-op is hosted and joined **from inside a loaded save** (not from the title screen).

1. Load into your game (the hub or any level).
2. Open the **Options** menu and go to the **SULFUR Together** page.
3. Set your **Player name**.
4. **To host:** press **Create game**. Then either:
   - **Steam:** press **Invite Friends via Steam** — no port forwarding needed; or
   - **Direct IP:** share the **LAN address** shown on the page (and, over the internet, forward the UDP port or use a VPN LAN). Everyone must use the same **Connection key**.
5. **To join:**
   - **Steam:** accept the invite (it joins automatically once you load a save), or paste the host's **Steam ID** and press **Join via Steam**; or
   - **Direct IP:** enter the host's **address**, **port**, and **connection key**, then press **Join game**.
6. Use **Close room** (host) or **Leave** (client) to end the session. Going to the main menu ends it too. To play together again, load a save, then host or join as before.

Your settings save automatically as you type.

### Features

- Host-authoritative multiplayer over LiteNetLib
- Synced procedural level generation, seeds, and level transitions
- Remote players, held weapons, and player projectiles
- Enemy movement/combat sync; host-authoritative enemy damage, deaths, and ranged attacks
- Every player's hits follow the game's own damage rules (critical hits, body parts, resistances, on-hit enchantments)
- Co-op downed / revive / death flow with an on-screen rescue prompt
- Reviving, entering a sealed boss arena and declining a vote also work on a gamepad
- Boss-encounter sync for several bosses (Cousin, Witch, Lucia, Desert boss, Terrorbaum, Black Guild Cardinal, …)
- Synced destructible objects and player-dropped items
- Give ammo and money to teammates from the inventory's ammo and money rows
- Independent per-player character, inventory, equipment, progression, and save
- Team marks: hitting an enemy a teammate just hit deals more damage, with tougher enemies to match (host settings)
- Friendly-fire session setting (chosen by the host)
- Optional shared world loot, and host-gated developer mode (session vote), as host session settings
- Endless Mode co-op — a shared arena, waves, and enemies, with independent or shared progression (a group card vote)
- End-of-run stats cards and join/leave notifications
- 15-language interface

### Saves, inventory, and loot

SULFUR Together does **not** use a shared character save. Each player keeps their own character, inventory, equipment, progression, personal loot, and save data. Items you deliberately drop into the world can be picked up by others, and you can give ammo and money the same way: in the inventory, left click an ammo or money row to drop one box or 100 money (hold for more), or right click to drop all of it. **Optional shared loot** is available too — the host can turn on *Shared loot* on the connect page, which shares enemy, crate, chest, and hatbox/register loot (first player to grab each item takes it). It is **off by default**; otherwise each player gets their own loot as before.

### No-pause multiplayer

The world does **not pause** while multiplayer is active — opening the inventory, the pause menu, dialogue, or moving the window out of focus does not stop the game. This is intentional, so players don't desync. **Get to a safe spot before opening menus.**

### Playing with other mods

SULFUR Together does not synchronize other mods. Content another mod adds — its enemies, its objects, its effects — normally exists only on the screen of whoever's game created it, so it can look broken in co-op even when both players have the mod installed.

Mods that want their content to work in a session can integrate with SULFUR Together directly. There is a small public API for handing spawns to the host, keeping a mod's own objects out of the shared mirror, sending a mod's own messages between players, asking whether a player is down, and learning how the host settled a client's hits (for damage numbers and hit feedback). **False Gods** uses it. If you are a mod author, the details are in the GitHub repository.

Everyone in a session should run the **same set of mods**, not just the same version of this one.

Some content mods register the items they add with SULFUR Together. If you join a host whose registered content isn't the same as yours, you're told before the join goes through and can back out. If you join anyway, items from that content are left out between the two of you instead of showing up as the wrong item.

### Known issues

- A client that loads a boss level ahead of the host can desync (e.g. Cousin "infinite dialogue").
- In Shared Endless Mode, a level-up card can occasionally show the wrong art or text on one screen (the vote and the reward are still correct).
- Some enemies may briefly snap, teleport, or animate incorrectly.
- Bosses beyond the tested set may have serious sync problems.
- Blood, particles, sounds, and some animations are not always synchronized.
- Player collision is experimental; remote sprites/weapons are still being refined.
- Sessions with 4+ players are untested — 2 players is the most predictable.
- A teammate's melee swing is heard but not animated.
- Trap doors that slam shut behind you close only for the player who triggered them.

This list is not exhaustive.

**Note (by design):** In Endless, changing arena vacuums up every remaining XP orb at once. The base game's level-up zeroes your XP bar — it does not carry the excess — and grants one level per card, so a large lump of XP absorbed at a transition only yields a single level-up. This is vanilla behavior; the mod deliberately leaves the level-up logic unchanged.

### Feedback & bug reports

**Thunderstore does not support bug reports or comments**, so please report elsewhere:

- **GitHub Issues (recommended):** https://github.com/ryuka-dev/SULFUR-Together/issues/new/choose (the report form asks for everything needed to track a problem down)
- **Nexus Mods:** the mod's **Bug Reports** section

The logs are the most useful part of a report. Please attach both of these, from the host **and** the client:

- `LogOutput.log`, in your mod manager profile's folder under `BepInEx\`
- `Player.log`, in `%USERPROFILE%\AppData\LocalLow\Perfect Random\SULFUR\`

Both files are overwritten the next time the game starts, so copy them right after the problem happens (the previous session's game log is `Player-prev.log`). Also say who hosted, where it happened (level/boss), who triggered it, what each player saw, whether it reproduces, and which other mods you have installed.

### Disclaimer

This is an unofficial, fan-made mod. It is **not** affiliated with or endorsed by Perfect Random or the SULFUR developers. SULFUR and its assets are the property of their respective owners.

---

## 简体中文

**SULFUR Together** 是一个让你和好友**联机合作**游玩 SULFUR 的模组。一起探索相同的随机生成关卡、并肩作战、救起倒地的队友、看到彼此的武器和攻击、破坏场景物件，并为对方丢下物品。

现在**在游戏内即可联机**——内置菜单支持通过 **直连 IP** 或 **Steam** 创建/加入房间，**无需手动改配置文件**。

### ⚠️ 游玩前须知

SULFUR Together 已结束公开测试，转为正式版：整套合作流程可以从头玩到尾。不过联机毕竟是在单人游戏之上搭建的，仍有一些粗糙之处，详见下方「已知问题」。

- 游玩前请**备份你的存档**。
- 所有玩家必须使用**相同版本的 SULFUR** 和**相同版本的 SULFUR Together**。
- 遇到问题欢迎反馈（见「反馈与错误报告」）。

### 环境要求

- **SULFUR**（Steam 版）
- **BepInEx 5**——作为依赖自动安装
- **SULFUR Native UI Lib 0.11.0**——作为依赖自动安装。它提供游戏内联机菜单、通知与多语言翻译。

如果使用下面推荐的模组管理器，你**无需**手动安装这些依赖。

### 安装教程（推荐使用 Gale）

**Gale** 是一个免费、对新手友好的模组管理器。如果你此前从未给游戏装过模组，请使用它。

1. 从官方页面下载 **Gale**：**https://github.com/Kesomannen/gale** ——打开 **Releases（发行版）** 一栏，下载适合你系统的最新安装包。
2. 安装并打开 Gale。当它询问要管理哪个游戏时，选择 **SULFUR**。
3. 打开 **Browse mods（浏览模组）** 标签页，搜索 **SULFUR Together**。
4. 点击 **Install（安装）**。Gale 会自动装好所需的一切（BepInEx 和 SULFUR Native UI Lib），你无需另行安装。
5. 在 Gale 内点击 **Launch game（启动游戏，已加载模组）** 按钮。首次启动会因为 BepInEx 初始化而稍慢一些。
6. 每一位想加入的玩家都要做同样的步骤，并安装**相同的版本**。

完成后，你就可以在游戏内创建或加入房间了。

<details>
<summary>手动安装（进阶，不使用模组管理器）</summary>

1. 为 SULFUR 安装 **BepInEx 5**。
2. 从 Thunderstore 下载 **SULFUR Native UI Lib** 和 **SULFUR Together**。
3. 把 `SULFUR Together.dll`、`LiteNetLib.dll` 和 `lang` 文件夹放进 `BepInEx/plugins/SULFUR Together/`，并用同样方式把 UI Lib 装进它自己的 `BepInEx/plugins/` 目录。
4. 启动游戏。

</details>

### 如何联机

联机需要在**已载入的存档中**进行（不能在标题界面）。

1. 载入你的游戏（大厅或任意关卡）。
2. 打开 **Options（设置）** 菜单，进入 **SULFUR Together** 页面。
3. 设置你的 **Player name（玩家名）**。
4. **作为房主：** 点击 **Create game（创建游戏）**，然后二选一：
   - **Steam：** 点击 **Invite Friends via Steam（通过 Steam 邀请好友）**——无需端口转发；或
   - **直连 IP：** 把页面上显示的 **LAN 地址** 分享给队友（跨公网时需转发 UDP 端口或使用虚拟局域网）。所有人必须使用相同的 **Connection key（连接密钥）**。
5. **作为加入者：**
   - **Steam：** 接受邀请（载入存档后会自动加入），或粘贴房主的 **Steam ID** 后点击 **Join via Steam**；或
   - **直连 IP：** 填入房主的**地址**、**端口**和**连接密钥**，再点击 **Join game（加入游戏）**。
6. 用 **Close room（关闭房间，房主）** 或 **Leave（离开，客机）** 结束会话。回到主菜单也会结束会话。想再一起玩，就载入存档，重新创建或加入。

设置会在你输入时自动保存。

### 功能一览

- 基于 LiteNetLib 的主机权威联机
- 同步的随机关卡生成、种子与关卡切换
- 远程玩家、手持武器与玩家子弹同步
- 敌人移动/战斗同步；主机权威的敌人伤害、死亡与远程攻击
- 合作的倒地/救援/死亡流程，附带屏幕救援提示
- 救援队友、进入已封门的 Boss 房、拒绝投票也可以用手柄操作
- 多个 Boss 的战斗同步（大表哥、女巫、Lucia、沙漠 Boss、恐怖树、黑帮红衣主教……）
- 可破坏物件与玩家丢落物品的同步
- 每位玩家独立的角色、背包、装备、进度与存档
- 合击标记：攻击队友刚命中的敌人伤害更高，敌人也相应更耐打（房主设置）
- 友军伤害（友伤）会话开关（由房主决定）
- 可选的共享世界掉落，以及需全员授权或投票开启的开发者模式（均为房主会话设置）
- 无尽模式联机——共享的竞技场、波次与敌人，进度可选独立或共享（组队选卡投票）
- 结算统计卡片与加入/离开通知
- 15 种语言界面

### 存档、背包与掉落

SULFUR Together **不使用**共享角色存档。每位玩家保留自己的角色、背包、装备、进度、个人掉落与存档数据。你**主动**丢到世界里的物品可以被其他人捡起。现在还提供**可选的共享掉落**——房主可在连接页开启 *Shared loot（共享掉落）*，此时敌人、木箱、宝箱以及帽盒/收银机的战利品都会共享（谁先捡到归谁）。该功能**默认关闭**；关闭时每位玩家和以前一样获得各自的掉落。

### 联机不暂停

联机进行时游戏世界**不会暂停**——打开背包、暂停菜单、对话或把窗口切到后台都不会让游戏停下。这是**有意为之**，以避免玩家之间不同步。**打开菜单前请先到安全的位置。**

### 与其他模组一起游玩

SULFUR Together 不会同步其他模组。别的模组添加的内容——它的敌人、物件、特效——通常只存在于生成它的那一方的画面上，所以即使双方都装了同一个模组，联机时看起来也可能是坏的。

希望自己的内容在联机中正常工作的模组，可以直接与 SULFUR Together 对接。这里提供了一套小而完整的公开 API：把生成交给主机、把模组自己的物件排除在共享镜像之外、在玩家之间收发模组自己的消息，以及查询某位玩家是否已经倒地。**False Gods** 正在使用它。模组作者可在 GitHub 仓库中查看细节。

同一房间内的所有人应当使用**相同的模组组合**，而不只是本模组的相同版本。

### 已知问题

- 客机若比房主提前进入 Boss 关，可能不同步（例如表亲“无限对话”）。
- 共享无尽模式下，升级选卡偶尔会在某一方屏幕上显示错误的图标或文字（投票与获得的奖励始终正确）。
- 部分敌人可能出现瞬移、抽动或动画错误。
- 已测试之外的 Boss 可能存在严重同步问题。
- 血液、粒子、音效与部分动画不一定同步。
- 玩家碰撞仍是实验性的；远程贴图/武器仍在打磨中。
- 4 人及以上的会话未经测试——2 人最为稳定。
- 队友的近战挥砍只有声音，没有动作。
- 在身后砸下的陷阱门只会对触发它的玩家关闭。

以上并非完整清单。

**说明（原版设定）：** 无尽模式切换竞技场时会一次性吸收所有剩余的经验球。原版的升级会把经验条清零——不保留溢出——且每张卡只升一级，因此在切换时一次性吸收的大量经验也只会带来一次升级。这是原版行为；本 mod 特意保留升级逻辑、不做修改。

### 反馈与错误报告

**Thunderstore 不支持提交反馈或评论**，因此请通过以下渠道反馈：

- **GitHub Issues（推荐）：** https://github.com/ryuka-dev/SULFUR-Together/issues/new/choose （报告表单会列出排查所需的全部信息，用中文填写也可以）
- **Nexus Mods：** 模组页面的 **Bug Reports** 栏目

报告里最有用的是日志。请附上房主与客机**双方**的这两个文件：

- `LogOutput.log`：在模组管理器配置档（profile）文件夹的 `BepInEx\` 下
- `Player.log`：在 `%USERPROFILE%\AppData\LocalLow\Perfect Random\SULFUR\` 下

这两个文件在下次启动游戏时会被覆盖，请在出问题后立刻复制出来（上一次的游戏日志是同目录下的 `Player-prev.log`）。另外请说明谁是房主、问题发生在哪里（关卡/Boss）、由谁触发、每位玩家各自看到了什么、能否复现，以及你安装的其他模组。

### 免责声明

这是一个非官方的粉丝制作模组，**并非**由 Perfect Random 或 SULFUR 开发者授权或认可。SULFUR 及其素材归各自的权利人所有。

---

## 日本語

**SULFUR Together** は、SULFUR を**協力プレイ（Co-op）**で遊ぶためのMODです。同じ自動生成ステージを一緒に探索し、敵と共に戦い、倒れた仲間を蘇生し、お互いの武器や攻撃を確認し、オブジェクトを破壊し、アイテムを落として渡し合えます。

接続は**ゲーム内で完結**します——**ダイレクトIP**または**Steam**でホスト／参加できる専用メニューを内蔵。**設定ファイルを編集する必要はもうありません。**

### ⚠️ プレイする前に

SULFUR Together はパブリックベータを終え、正式版になりました。協力プレイの流れは最初から最後まで遊べます。ただし一人用のゲームの上に作ったマルチプレイなので、粗い部分はまだ残っています——下の「既知の問題」をご覧ください。

- プレイ前に**セーブデータをバックアップ**してください。
- 全プレイヤーが**同じバージョンの SULFUR** と**同じバージョンの SULFUR Together** を使用する必要があります。
- 不具合を見つけたら報告をお願いします（「フィードバックと不具合報告」を参照）。

### 動作環境

- **SULFUR**（Steam版）
- **BepInEx 5**——依存関係として自動でインストールされます
- **SULFUR Native UI Lib 0.11.0**——依存関係として自動でインストールされます。ゲーム内の接続メニュー・通知・翻訳を担います。

下記のMODマネージャーを使えば、これらを手動でインストールする必要は**ありません**。

### インストール方法（Gale を推奨）

**Gale** は無料で初心者にも扱いやすいMODマネージャーです。MODを入れるのが初めての方は、これを使ってください。

1. 公式ページから **Gale** をダウンロード：**https://github.com/Kesomannen/gale** ——**Releases** の項目を開き、お使いの環境向けの最新版を入手します。
2. Gale をインストールして起動します。管理するゲームを尋ねられたら **SULFUR** を選びます。
3. **Browse mods** タブを開き、**SULFUR Together** を検索します。
4. **Install** をクリックします。Gale が必要なもの（BepInEx と SULFUR Native UI Lib）を自動でまとめて導入するので、個別に入れる必要はありません。
5. Gale 内の **Launch game（MOD適用で起動）** ボタンを押します。初回起動は BepInEx の初期化のため少し時間がかかります。
6. 参加したいプレイヤー全員が同じ手順を行い、**同じバージョン**をインストールしてください。

これで、ゲーム内からホスト／参加できます。

<details>
<summary>手動インストール（上級者向け・マネージャーなし）</summary>

1. SULFUR に **BepInEx 5** をインストールします。
2. Thunderstore から **SULFUR Native UI Lib** と **SULFUR Together** をダウンロードします。
3. `SULFUR Together.dll`、`LiteNetLib.dll`、`lang` フォルダを `BepInEx/plugins/SULFUR Together/` に入れ、UI Lib も同様にそれ専用の `BepInEx/plugins/` フォルダへ入れます。
4. ゲームを起動します。

</details>

### 接続方法

Co-op は**セーブをロードした状態**でホスト／参加します（タイトル画面では不可）。

1. ゲームをロードします（ハブまたは任意のステージ）。
2. **Options（設定）** メニューを開き、**SULFUR Together** ページへ進みます。
3. **Player name（プレイヤー名）** を設定します。
4. **ホストする場合：** **Create game（ゲームを作成）** を押し、次のいずれかを選びます：
   - **Steam：** **Invite Friends via Steam（Steamでフレンドを招待）** を押す——ポート開放は不要；または
   - **ダイレクトIP：** ページに表示される **LANアドレス** を共有します（インターネット越しの場合はUDPポートの開放、またはVPN LANを使用）。全員が同じ **Connection key（接続キー）** を使う必要があります。
5. **参加する場合：**
   - **Steam：** 招待を承認する（セーブをロードすると自動で参加）か、ホストの **Steam ID** を貼り付けて **Join via Steam** を押す；または
   - **ダイレクトIP：** ホストの**アドレス**・**ポート**・**接続キー**を入力し、**Join game（参加）** を押します。
6. **Close room（ホスト）** または **Leave（クライアント）** でセッションを終了します。メインメニューに戻ったときも終了します。また一緒に遊ぶには、セーブをロードして、もう一度ホストするか参加してください。

入力した設定は自動保存されます。

### 主な機能

- LiteNetLib によるホスト権威型マルチプレイ
- ステージ自動生成・シード・ステージ遷移の同期
- リモートプレイヤー、手持ち武器、プレイヤーの弾丸の同期
- 敵の移動／戦闘同期、ホスト権威の敵ダメージ・死亡・遠距離攻撃
- ダウン／蘇生／死亡の協力フロー（画面上の救助プロンプト付き）
- 味方の救助、封鎖後のボス部屋への入室、投票の拒否は、ゲームパッドでも行えます
- 複数ボスの戦闘同期（カズン、ウィッチ、Lucia、砂漠ボス、テラーバウム、ブラックギルド枢機卿 ほか）
- 破壊可能オブジェクトとプレイヤーが落としたアイテムの同期
- プレイヤーごとに独立したキャラクター・インベントリ・装備・進行・セーブ
- 連携マーク：味方が直前に攻撃した敵へのダメージが上がり、そのぶん敵も強化されます（ホスト設定）
- フレンドリーファイア（同士討ち）のセッション設定（ホストが決定）
- 任意の共有ワールド戦利品と、全員の権限または投票で有効化する開発者モード（いずれもホストのセッション設定）
- エンドレスモードの協力プレイ——アリーナ・ウェーブ・敵を共有し、進行は独立または共有（合同カード投票）を選択可能
- リザルト統計カードと参加／退出の通知
- 15言語対応のインターフェース

### セーブ・インベントリ・戦利品

SULFUR Together は共有キャラクターセーブを**使いません**。各プレイヤーは自分のキャラクター・インベントリ・装備・進行・個人戦利品・セーブデータを保持します。あなたが**意図的に**ワールドへ落としたアイテムは他のプレイヤーが拾えます。さらに**任意の共有戦利品**も利用できます——ホストが接続ページで *Shared loot（共有戦利品）* をオンにすると、敵・木箱・宝箱・帽子箱／レジの戦利品が共有されます（各アイテムを最初に拾った人が入手）。**既定ではオフ**で、オフの場合は従来どおり各プレイヤーが自分の戦利品を得ます。

### 一時停止しないマルチプレイ

マルチプレイ中はゲーム世界が**停止しません**——インベントリ、ポーズメニュー、会話を開いても、ウィンドウを非アクティブにしてもゲームは止まりません。これはプレイヤー間のずれを防ぐための**意図的な仕様**です。**メニューを開く前に安全な場所へ移動してください。**

### 他のMODと一緒に遊ぶ

SULFUR Together は他のMODを同期しません。他のMODが追加した内容——その敵・オブジェクト・エフェクト——は通常、それを生成した側の画面にしか存在しないため、両者が同じMODを入れていても協力プレイでは壊れて見えることがあります。

自分の内容をセッション内で正しく動かしたいMODは、SULFUR Together と直接連携できます。生成をホストに委ねる、MOD自身のオブジェクトを共有ミラーから除外する、MOD独自のメッセージをプレイヤー間でやり取りする、プレイヤーがダウンしているかを問い合わせる——ための小さな公開APIが用意されています。**False Gods** がこれを利用しています。MOD作者の方は GitHub リポジトリに詳細があります。

同じセッションの全員が、本MODの同じバージョンだけでなく、**同じMOD構成**で遊んでください。

### 既知の問題

- クライアントがホストより先にボスステージへ入ると同期がずれることがあります（例：カズンの「無限会話」）。
- 共有エンドレスモードでは、レベルアップ時のカードが片方の画面で誤ったアートやテキストで表示されることがあります（投票と獲得する報酬は常に正しい）。
- 一部の敵が瞬間移動・カクつき・アニメーション不正を起こすことがあります。
- テスト済み以外のボスは深刻な同期問題を抱えている場合があります。
- 血・パーティクル・効果音・一部アニメーションは必ずしも同期しません。
- プレイヤー同士の当たり判定は実験的で、リモートのスプライト／武器は調整中です。
- 4人以上のセッションは未検証です——2人が最も安定します。
- 味方の近接攻撃は音だけで、モーションは表示されません。
- 背後で閉まる罠の扉は、作動させたプレイヤーの画面でだけ閉まります。

これは完全な一覧ではありません。

**補足（仕様）：** エンドレスモードでアリーナが切り替わる際、残っている経験値オーブが一度にすべて回収されます。ベースゲームのレベルアップは経験値バーをゼロにし——超過分は繰り越されません——カード1枚につき1レベルのみ上昇するため、切り替え時にまとめて回収された大量の経験値でも上昇は1レベルだけです。これはバニラの挙動であり、本 mod はレベルアップのロジックを意図的に変更していません。

### フィードバックと不具合報告

**Thunderstore は不具合報告やコメントに対応していません**。以下からご報告ください：

- **GitHub Issues（推奨）：** https://github.com/ryuka-dev/SULFUR-Together/issues/new/choose （報告フォームに、原因の調査に必要な項目がまとまっています）
- **Nexus Mods：** MODページの **Bug Reports** セクション

報告でいちばん役に立つのはログです。ホストとクライアント**両方**の次のファイルを添えてください：

- `LogOutput.log`：MODマネージャーのプロファイルフォルダ内の `BepInEx\`
- `Player.log`：`%USERPROFILE%\AppData\LocalLow\Perfect Random\SULFUR\`

どちらも次にゲームを起動すると上書きされるので、問題が起きた直後にコピーしてください（前回のセッションのゲームログは同じフォルダの `Player-prev.log` です）。あわせて、誰がホストか、どこで起きたか（ステージ／ボス）、誰が何を起こしたか、各プレイヤーに何が見えたか、再現するか、導入している他のMODも書いてください。

### 免責事項

これは非公式のファンメイドMODであり、Perfect Random や SULFUR 開発者と提携・承認されたものでは**ありません**。SULFUR およびその素材は、それぞれの権利者に帰属します。
