# OthelloAutoTrackerScene 技術仕様書
**プロジェクト名**: AROthelloMaster (XREAL One Pro グラス + XREAL Beam Pro)
**対象シーン**: `Assets/Othello/Scenes/OthelloAutoTrackerScene.unity`
**改訂日**: 2026年11月26日
**バージョン**: 2.0.0（旧版「盤面判定基準フィードバックにおける統計学的アプローチ 技術仕様書 v1.0.0」を本シーンの範囲に再構成）

---

## 1. 概要

### 1.1 目的
グラス搭載の RGB カメラで実物のオセロ盤を認識し、次の 3 つをリアルタイムに行う。
1. 盤面 64 マスの石（黒・白・なし）を判定する。
2. 盤の 3D 位置・姿勢を推定し、AR の盤（ワイヤーフレーム）を実物に重ねる。
3. 白番の合法手を AR 上と手元画面にハイライト表示する。

### 1.2 範囲
本書の対象は `OthelloAutoTrackerScene.unity` に配置されたオブジェクトと、そこから呼ばれるスクリプト・ネイティブプラグインに限る。対象外のものは [12 章](#12-本書の対象外) に挙げる。

### 1.3 動作環境
| 項目 | 内容 |
| :--- | :--- |
| Unity | 6000.3.19f1 / URP 17.3.0 |
| XR | AR Foundation 6.3.5、XR Interaction Toolkit 3.3.2、XREAL XR Plugin（`com.xreal.xr`、ローカルパッケージ） |
| 実機 | XREAL One Pro グラス + XREAL Beam Pro（Android、ARM64、API Level 29 以上） |
| ネイティブ | `libOthelloCvPlugin.so`（`NativePlugin/OthelloCvPlugin.cpp`、OpenCV for Android） |

### 1.4 ビルド
- メニュー **Build > Build Android (Othello Auto Tracker)**（`BuildScript.BuildAndroidAutoTracker`）でビルドする。
- 出力先は `Builds/Android/AROthelloMaster-AutoTracker.apk`。
- ビルドは最初に `CreateOthelloAutoTrackerScene.GenerateScene()` を呼び、**シーンを作り直してから**ビルドする（[11 章](#11-既知の制約と注意点) 参照）。
- ビルド時に設定される項目: IL2CPP、ARM64、OpenGLES3、XREAL `SupportMultiResume = true`（グラスと Beam Pro の 2 画面を別々に表示）、`StereoRendering = MultiPass`、`CAMERA` 権限、XR Management の自動初期化。
- `EditorBuildSettings` に登録されているシーンは本シーンのみ。

---

## 2. シーン構成

### 2.1 階層
```
Directional Light                  [Light]
XR Origin (XR Rig)                 [XROrigin]  (TrackingOriginMode: Device, CameraYOffset 1.1176)
└ Camera Offset
  └ Main Camera                    [Camera, XREALCameraPoseTracker]
    └ Glasses_Visualizer           (Layer: GlassesVisualizer) グラスの形をしたモデル・軸・視線コーン
Overhead_Camera                    [Camera]  → RT_OverheadView (512x512)
Overhead_Reference_Grid            (Layer: GlassesVisualizer) 床グリッド・ワールド軸
EventSystem                        [EventSystem, StandaloneInputModule]
OthelloLogic                       [OthelloLogic]
OthelloBoard_AR_Target             [MeshRenderer(Cube), OthelloBoardVisualizer]
└ ForwardIndicator                 盤の奥方向を示すバー
CustomScreenLogger                 [CustomScreenLogger]
OthelloAR_AutoTracker              [OthelloAutoTracker, PerformanceLogger]
Canvas_AR_Debug                    [Canvas: Screen Space - Camera (Main Camera, 距離 1m)]
├ Preview_Panel_Glasses / RawImage_DebugPreview
└ Log_Panel_Glasses / Text_GlassesLog
Canvas_BeamPro_Handheld            [Canvas: Screen Space - Overlay]
├ Header_Panel_Handheld / Text_Title
├ Preview_Panel_Handheld / RawImage_HandheldPreview
├ Overhead_Panel_Handheld / RawImage_OverheadView
├ Log_Panel_Handheld / Text_HandheldLog
├ Offset_Panel_Handheld            位置オフセット調整 UI
├ MiniBoard_Panel_Handheld / RawImage_MiniBoard, Text_MiniBoardStatus
└ ActionBar_Handheld               軸反転・再設定・ログ記録ボタン
```

### 2.2 主要オブジェクトの役割
| オブジェクト | 役割 |
| :--- | :--- |
| `Main Camera` | グラスの視点。背景は黒（透過表示）、FOV 60、Near 0.05m。`XREALCameraPoseTracker` が頭の姿勢をそのまま反映する。 |
| `OthelloBoard_AR_Target` | AR の盤。Scale が (0.228, 0.018, 0.228) なので、子オブジェクトは [-0.5, +0.5] の正規化座標で配置する。初期位置はカメラ前方 0.6m。 |
| `OthelloAR_AutoTracker` | 認識・姿勢推定・UI 制御を行う中核コンポーネントと、性能ログ記録を持つ。 |
| `Overhead_Camera` | 斜め上から俯瞰した確認用の映像を `RT_OverheadView` に描き、Beam Pro 画面に出す。`GlassesVisualizer` レイヤーを描くのはこのカメラだけ。 |
| `Glasses_Visualizer` / `Overhead_Reference_Grid` | 俯瞰映像でグラスの位置と向き、床のスケールを確認するためのもの。グラス側では表示しない（起動時に他のカメラの CullingMask から外す）。 |

---

## 3. 処理フロー

```mermaid
flowchart TD
    A{カメラ入力} -- 実機: XREAL RGB --> B[YUV プレーンをコールバックで受信<br/>640x360 に縮小]
    A -- Editor / XREAL 起動失敗: WebCam --> C[WebCamTexture 640x480<br/>Update で新フレームを処理]
    B --> D[OthelloCvPlugin: 盤検出 → 射影変換<br/>→ 盤の線にマス目を合わせる → 64 マス判定・手の検出]
    C --> D
    D -- 未検出 --> X[何もしない<br/>0.5 秒経過でトラッキング喪失]
    D -- 検出 --> E[判定基準の表示を更新<br/>0.5 秒ごと]
    E --> F[OthelloBoardVisualizer.UpdateBoard<br/>DataLayer 更新 → 白番合法手 → 3D 表示・ミニ盤面]
    F --> G[4 隅から SolvePnP → ワールド姿勢<br/>厚み補正 + 位置オフセット]
    G --> H[Update: Lerp / Slerp で AR 盤を追従]
    F --> P[PerformanceLogger へ各処理時間・合法手を通知]
    G --> P
```

---

## 4. OthelloAutoTracker（`Assets/Othello/Scripts/OthelloAutoTracker.cs`）

### 4.1 シーン上の設定値
| フィールド | 値 | 説明 |
| :--- | :--- | :--- |
| `targetBoardTransform` | OthelloBoard_AR_Target | 追従させる AR の盤 |
| `trackingCamera` | Main Camera | 姿勢計算の基準カメラ |
| `previewRawImage` / `handheldPreviewRawImage` | RawImage_DebugPreview / RawImage_HandheldPreview | 認識結果を描いた画像の表示先 |
| `boardVisualizer` | OthelloBoard_AR_Target | 表示担当 |
| `webcamDeviceIndex` / `requestedResolution` | 0 / 640x480 | WebCam を使うときの設定 |
| `boardWidthMeters` / `boardDepthMeters` / `boardThicknessMeters` | 0.228 / 0.228 / 0.018 | 実物の盤の寸法 (m) |
| `positionLerpSpeed` / `rotationSlerpSpeed` | 12 / 12 | 追従の滑らかさ（係数 = `Time.deltaTime × 12`） |
| `trackingLostTimeout` | 0.5 秒 | この時間検出が途切れるとトラッキング喪失 |
| `customFx` / `customFy` | 0 | 0 のときはカメラの内部パラメータを自動で決める |
| `invertLocalY` / `invertLocalRotX` / `invertLocalRotZ` / `invertLocalRotY` | true / true / true / false | 軸反転の初期値（実行中に UI で切り替え可） |
| `statusLogInterval` | 0.5 秒 | 状態ログを出す間隔 |

`Awake` で `NativeOthelloRecognizer` を次の設定で作る: `WarpSize = 400`、`MinAreaThreshold = 4000`、`BlackThreshold = 65`、`WhiteThreshold = 165`、`TransparentBackground = false`（認識結果の画像にカメラ映像を背景として描く）。

### 4.2 カメラ入力
1. **実機**: `Start` で 6DoF モードへの切り替えを要求し（`XREALPlugin.SwitchTrackingTypeAsync(MODE_6DOF)`）、続けて `XREALRGBCameraTexture` のキャプチャを始める。失敗したら 1 秒ごとに最大 5 回やり直す。フレームは `OnNativeCameraPlanesAvailable` コールバックで YUV プレーンとして受け取り、640x360 で処理する。
2. **XREAL カメラが使えないとき（Editor を含む）**: `WebCamTexture` を使い、`Update` で新しいフレームが来たときだけ処理する。XREAL カメラがあとから起動できた場合は WebCam を止める。

### 4.3 カメラ内部パラメータ
次の優先順で決める。
1. Inspector の `customFx`・`customFy` が 0 より大きければその値を使う（主点は画像中心）。
2. XREAL から取得した RGB カメラの焦点距離・主点を、処理解像度に合わせて縮小した値。
3. 垂直 FOV からの推定（XREAL カメラは 35.5°、WebCam は 55°。主点は画像中心）。

頭の中心から RGB カメラまでの位置・向きのずれは `XREALPlugin.GetDevicePoseFromHead` で取得する。取得できない場合は (0, 0.02, 0.03) m を使う。

### 4.4 姿勢推定と座標変換
1. **盤の 3D 座標**（盤中心が原点、右手系）: 0 左奥 (-0.114, +0.114, 0)、1 右奥 (+0.114, +0.114, 0)、2 右手前 (+0.114, -0.114, 0)、3 左手前 (-0.114, -0.114, 0)。+X が右、+Y が奥、+Z が盤面の法線。
2. **PnP**: 実機ではネイティブの `OthelloCv_SolvePnP`（まず `SOLVEPNP_IPPE_SQUARE`、失敗したら `SOLVEPNP_ITERATIVE`）を使う。使えない場合は C# の平面ホモグラフィ分解（DLT で 8x8 の連立方程式を解き、Gram-Schmidt で直交化）で代わりに解く。
3. **妥当性チェック**: カメラから盤までの奥行きが 0.05m 以下、または 5.0m を超える場合は結果を捨てる。
4. **OpenCV（Y が下向き）から Unity カメラ座標へ**: 位置は `(tx, invertLocalY ? ty : -ty, tz)`。回転は回転行列の列ベクトルの Y 成分を反転して `LookRotation(盤の奥方向, 盤の法線)` を作る。さらに `invertLocalRot*` が true の軸は、クォータニオンの対応する成分の符号を反転する。
5. **ワールド座標へ**: RGB カメラ → 頭の中心（4.3 のずれ）→ `Main Camera` の Transform の順に変換する。
6. **厚み補正**: 認識できるのは盤の天面なので、法線と逆向きに厚みの半分（0.009m）ずらし、AR の盤の中心に合わせる。
7. **位置オフセット補正**: 4.6 の値を加える。
8. **追従**: 初めて検出したときは目標位置へすぐ移す。以降は `Update` で `Lerp`・`Slerp` を使って目標位置へ近づける。トラッキングを失ったあとは最後の位置にとどまる（非表示にはしない）。

### 4.5 石の判定基準の表示
- 石の判定はネイティブ側が毎フレーム、そのフレームの盤と比べて行う（[6 章](#6-石の判定緑の割合と周りの盤との明るさ)）。起動時の閾値キャリブレーションはもう行わない。
- 盤を検出したフレームで 0.5 秒ごとに `OthelloCv_GetLastJudgeInfo` から判定基準を取り出し、`OthelloBoardVisualizer.CalibrationStatusText` に出す（ミニ盤面の下に `[Judge] green 0.40 (cut 0.16) | felt 85 | grid -0.43 -0.04` のように表示）。
  - `green` は盤の緑の割合の基準（盤全体）、`cut` はその 0.4 倍、`felt` は空きマスの明るさ。
  - `grid` は盤の線に合わせたマス目の、緑の輪郭からのずれ（段・列、マス単位。`-0.43` は奥の段の 0.43 マス分が枠に隠れていたこと）。線が見えず合わせられなかったときは `grid -`。
  - 手がマスにかかっていると `| hand 3`（マスの数）、盤のまわりにあると `| near 0.8%`（手の画素の割合）が付く。どちらかが付いたフレームの盤面は使わない。
- 手がかかったフレームでは、`OthelloAutoTracker` は盤の表示も実験への通知もしない（姿勢の更新は続ける）。
- 再設定ボタン（`Btn_Recalibrate` → `RequestRecalibration()`）を押すと、次の検出時にこの内容を画面ログにも出す。

### 4.6 位置オフセット補正（±6cm）
座標系を 3 種類から選び、それぞれ X/Y/Z を -6.0〜+6.0 cm の範囲で調整できる。値はモードごとに別々に保存する。
| モード | X | Y | Z |
| :--- | :--- | :--- | :--- |
| `ViewHorizontal`（初期値） | 視線の左右（水平面に投影） | 鉛直方向 | 視線の前後（水平面に投影） |
| `BoardLocal` | 盤の左右 | 盤の法線 | 盤の奥・手前 |
| `WorldAbsolute` | ワールド X | ワールド Y | ワールド Z |

- **Quick -3cm**: 今のモードの Z を -0.03m にする（盤が奥に約 3cm ずれる問題への対処）。
- **Reset**: 今のモードの値を 0 に戻す。
- 値は PlayerPrefs に保存し、次回起動時に読み込む（[9 章](#9-永続化データplayerprefs) 参照）。

### 4.7 状態ログ
0.5 秒ごとに画面ログへ次の内容を出す。
- トラッキング中: `[BOARD]` 盤の位置・回転・カメラからの距離、`[HEAD]` 頭の位置・回転、FPS、軸反転の状態。
- 盤を探しているとき: `[SEARCH]` FPS と頭の姿勢。

---

## 5. 盤面認識（`NativeOthelloRecognizer.cs` / `NativePlugin/OthelloCvPlugin.cpp`）

### 5.1 盤検出（`ProcessBgrImage`）
1. BGR を HSV に変換し、緑のフェルトを `inRange(H 35–85, S 50–255, V 50–255)` で取り出す。5x5 のクロージングで隙間を埋める。
2. 外側の輪郭を抽出し、**凸包**（`convexHull`）をとってから `approxPolyDP`（周長の 3%）で 4 頂点の凸多角形に近似できるもののうち、面積が `MinAreaThreshold`（4000 px²）を超えて最大のものを盤とみなす。凸包をとるのは、斜めから見たとき端の列の石が緑の輪郭を内側に削り、四角形として見つからなくなるのを防ぐため。
3. 4 隅を「x+y が最小 = 左上、最大 = 右下、残り 2 点は x−y で左右を分ける」規則で並べ、400x400 px に射影変換する。
4. **マス目を盤の線に合わせ直す**（`FitGridLines`）。斜めから見ると枠が奥の段の一部を隠すので、緑の輪郭の四隅から 8 等分するとマス目が手前にずれる（[6.1](#61-背景) の 4）。
   - 変換した画像の輝度から周り 21x21 px の平均を引き、行ごと・列ごとに中央値をとる。マスの線のところが負になる。
   - 境目の位置を「ずれ o + k × 間隔 p（k = 0〜8）」とし、間隔 p をマスの 0.88〜1.16 倍、ずれ o を ±p/2 の範囲で 0.25 px ずつ動かして、線の位置での値の平均が一番小さい組を選ぶ。ただし、マス目は見えている緑をすべて覆い、はみ出しは合わせて 0.6 マスまで（枠は外側の段を隠すことはあっても、緑を増やすことはない）。
   - 行・列とも線の値の平均が −1.0 より小さいときだけ合わせ直す。線が見えない（ぼけている）ときは緑の輪郭のまま。
   - 合わせ直したら、その位置で 400x400 px に射影変換し直す。4 隅（`outCorners`、姿勢推定に使う）は緑の輪郭のままにする。
5. 1 マス 50px のうち、外周 6px を除いた**上半分**（横 38px × 縦 19px、画像の上 = カメラから見て奥側）を画素ごとに見る。ただし、緑の輪郭の外（枠に隠れていた部分）は使わず、縁から 8px（奥の縁は 15px）内側から使う。奥の縁は、四隅のぶれが盤の上で一番大きくなる（奥の 1 px が盤の上では数 px）ため。
   - **緑の割合** = (G − max(R, B)) / max(輝度, 20)。影で暗くなってもほとんど変わらない。
   - **輝度** = BGR 3 チャンネルの平均（HSV の V ではない）
   - **彩度 S**（0–255）、**色相 H**（0–180）（マスの平均を調査用に保存するだけで、判定には使わない）
6. [6 章](#6-石の判定緑の割合と周りの盤との明るさ)の規則で、黒・白・石なしを決め、手を検出する。`BlackThreshold`・`WhiteThreshold` は互換のために渡しているが、もう使わない。
7. 64 マスの統計値はプラグイン内に保存し、`OthelloCv_GetLastCellStats`（輝度・彩度・色相）と `OthelloCv_GetLastJudgeInfo` で取り出せる。後者は 8 個の値（盤の緑の割合の基準、緑とみなす下限、空きマスの明るさ、手がかかったマスの数、盤のまわりの手の画素の割合、マス目の段・列のずれ、線に合わせられたか）と、各マスの緑の割合を返す。C# 側は `NativeOthelloRecognizer.JudgeInfo`（`HandSeen` で、そのフレームを使わないかが分かる）。

### 5.2 認識結果の画像
- 検出できたとき: カメラ映像に、盤の輪郭（黄、太さ 4。手がマスにかかっているか盤のまわりにあって使わないフレームは橙）と判定した石（黒・白の円 + 緑の縁。円は盤の線に合わせたマス目の中央に描く）を重ねる。
- 検出できないとき: Canny エッジ（シアン）と緑領域の輪郭を重ねる。
- YUV 入力のときは左上に緑の点を描き、OpenCV が動いていることを示す。
- 結果の画像は `RawImage_DebugPreview`（グラス）と `RawImage_HandheldPreview`（Beam Pro）に表示する。

### 5.3 出力
- 盤面は `DiscColor[8, 8]`（`[行, 列]`、`None = 0, Black = 1, White = 2`）。行 0 が奥、列 0 が左。
- 4 隅は `Vector2[4]` の画像座標（0 左上、1 右上、2 右下、3 左下）。

---

## 6. 石の判定（緑の割合と周りの盤との明るさ）

### 6.1 背景
以前は、マスの中央の輝度を盤全体で 1 組の閾値（黒 < `BlackThreshold`、白 > `WhiteThreshold`）と比べていた。閾値は起動後に初めて盤を検出したフレームで Multi-Otsu により 1 回だけ決めていた。真上から見ると問題ないが、自然な角度（斜め）から見ると黒石が不安定になった。原因は次の 3 つ。

1. **盤の明るさのむら**: 斜めから見ると盤の緑の輝度が奥と手前で大きく変わる（実機の写真で 61〜93）。空盤スタートでは閾値が「フェルト平均 − 3.5σ」で決まるため、むらが大きいほど黒の閾値が下がり、下限の 20 に張り付いた。黒石（38〜52）は 20 より明るいので数えられない。閾値をどこに置いても、一番暗い空きマス（61）と一番明るい黒石（52）の差が 9 しかなく、黒石の見落としか空きマスの誤検出が起きる。
2. **石の厚み（視差）**: 斜めから見ると石の上面が奥へずれ、手前に石の側面が見える。黒石の側面の下半分は白なので、マスの中央を測ると黒石が明るく測られる（真上なら 25〜35 程度、写真では 38〜52）。
3. **端の石で盤を見失う**: 水平から 35° 以下では、端の列の石が緑の輪郭を内側に削り、盤が四角形として見つからなくなる（紙の 24 パターンのうち 22 は端の列に石がある）。

上半分で判定する方式（6.3）にしたあと、実機のグラスの録画（2026-11-29）で、黒が白になる・手の判定がちらつく問題が残った。原因は次の 3 つ。

4. **マス目のずれ**: 斜めから見ると枠が奥の段を一部隠す（録画では 0.4 マス分）。緑の輪郭の四隅から 8 等分すると、マス目が奥の段で 0.4 マス、中ほどで 0.2 マスほど手前にずれ、「上半分」の窓が石の白い側面にかかる。平均輝度で白黒を決めていたので、黒石が明るく測られた（黒石を奥の段に移すと周りの盤との比が 0.7 から 1.01 へ上がり、白の境目 1.3 に近づいた。四隅のぶれが加わると越える）。

   ![録画フレームを盤の平面に戻した画像。左が緑の輪郭から割ったマス目、右が盤の線に合わせたマス目。紫の枠が判定に使う上半分](images/grid_misalignment_1129.png)

5. **青く写る黒石を手と判定**: XREAL のカメラでは黒石が少し青く写る（B 50・G 45・R 39 程度）。手の画素の条件「G − max(R, B) < −8」に一部の画素がかかり、手から離れた黒石のマスが、四隅を少しずらした 100 回のうち 85 回で「手がかかっている」になった。そのたびにフレームを捨てていた。
6. **盤の縁にかかった手でマス目が歪む**: 指が盤の手前の角にかかると、緑の輪郭の角が約 20 px 内側に縮んだまま四角形として見つかる。マス目が歪んで誤った盤面が出るが、手は判定の窓の外にあるので検出されない（録画の手を別のフレームに 625 か所ずらして重ねたうち 19 か所）。

### 6.2 実験: マスの上側と下側
各マスを上半分（画像の上 = カメラから見て奥）と下半分に分けて測った（`render.py` で 5mm 厚の石を置いた盤を描き、角度を 90°〜40° に変えた）。

| 測った場所 | 空きマス | 黒石 | 白石 |
| :--- | :--- | :--- | :--- |
| 上半分の輝度 | 44〜92 | 36〜48 | 193〜231 |
| 下半分の輝度 | 45〜111 | 36〜97 | 67〜223 |
| 上半分の緑の濃さ G − max(R, B) | 45〜91 | −1〜12 | −0〜11 |

- 下半分は、斜めになるほど石の側面（黒石なら白、白石なら黒）と、手前の列の石の上面が混ざり、白と黒が重なる。
- **上半分は角度によらず、白（193 以上）と黒（48 以下）がはっきり分かれる。**
- 石かどうかは、輝度より緑の濃さの方がはっきり分かれる（空きマス 45 以上、石 12 以下）。HSV の彩度でも分かれるが、暗い黒石で値がばらつく（写真で 116〜150 対 盤 234 以上）。

### 6.3 判定の規則（`OthelloCvPlugin.cpp`）
マス目は盤の線に合わせ直したもの（5.1 の 4）。各マスの上半分（5.1 の 5）の画素の **緑の割合** $g = (G - \max(R,B)) / \max(v, 20)$ と **輝度** $v$ を使う。

1. **盤の緑の基準** $g_f$ = その段と前後の段（端の段は 2 段、16 マス。ほかは 3 段、24 マス）の $g$ の平均の上位 25% の値。斜めから見ると $g$ は奥ほど下がる（録画で手前 0.45、奥 0.22）ので、段ごとに基準をとる。画面表示の `green` は 64 マス全体の上位 25%。
2. **緑の画素**: $g > 0.4\,g_f$ の画素（$g_f$ はその画素がある段の基準）。
3. **石かどうか**: 上半分の緑の画素が半分に満たないマスが石。石の上面が少しずれて盤の緑が混ざっても、画素の数で数えるので崩れない。
4. **手かどうか**: $g < -0.12$ かつ $G - \max(R,B) < -15$ の画素は手（肌は赤、手袋は青が強い）。黒石は少し青く写る（$G - B$ が −5 前後）ので、−15 より緑が低いものだけを手とする。次のどちらかなら、**そのフレームの盤面は使わない**。`OthelloAutoTracker` は盤の表示も実験への通知もしない（姿勢の更新は続ける）。
   - 手の画素が上半分の 15% を超えるマスが 1 つでもある（`OthelloCv_GetLastJudgeInfo` の 4 番目の値）。
   - **盤の内側と、そのすぐ外の余白**の中で、手の画素（3x3 のオープニングでばらばらの画素を除いたもの）が 0.1% を超える（5 番目の値）。手が盤の角や縁にかかって、マス目が歪んだフレームを捨てるため。
     - 余白は盤の平面で測った外周 0.4 マス（1 マス ≈ 2.85cm なので約 1.1cm。枠のあたりまで）。盤の線に合わせたマス目の 4 隅を外へ広げ、画像に戻した四角形を使うので、奥でも手前でも同じ幅になる。
     - 余白は `OthelloAutoTracker.handCheckMarginCells`（Inspector、0〜2 マス）で変えられる（ネイティブ側は `OthelloCv_SetHandCheckMargin`）。広げすぎると、盤の横の机や Beam Pro に反応して判定が止まる。
     - 以前は盤の 4 隅を画像の上で中心から 15% 広げていた。盤の平面で測ると 0.3〜0.8 マス外まで届き、左奥はとくに広かったため、盤の横の物で判定が止まることがあった。録画の手を 625 か所に重ねた試験では、余白 0.4 マスでも盤にかかった手 132 件をすべて捨て、誤った盤面は 0 件（0.3 マスでは 3 件通った）。
5. **白か黒か**: 石と判定したマスの緑でない画素の、**暗い方から 30% の輝度**を、周り 3x3 マスの緑の画素の平均輝度（同じ影の中の盤）と比べ、1.3 倍より明るければ白、そうでなければ黒。平均を使うと、黒石の白い側面が窓に入ったときに明るくなる。白石は上面が明るいので、暗い方の 30% でも明るい。周りの緑の画素が 200 個に満たなければ同じ列、それも足りなければ盤全体の緑の画素と比べる。

どの基準も同じフレームの盤から毎回取り直すので、照明・見る角度・影で値全体が変わっても崩れない。起動時のキャリブレーションも要らない。

### 6.4 検証
紙の 24 パターン（黒 168 石・白 30 石）を、見る角度 90°/60°/45°/40°/35°/30°、盤の明るさのむら 2 段階、盤の向き 0°/15° の 24 条件で描き、旧方式（同じ視点の空盤で閾値を決める）と比べた。

| | 黒の見落とし | 白の見落とし | 空きマスの誤検出 | 盤を見失った回数 |
| :--- | :--- | :--- | :--- | :--- |
| 旧方式 | 1686 / 4032 | 0 | 0 | 63 / 576 |
| 新方式 | 0 | 0 | 0 | 1 / 576 |

- 旧方式は、むらが大きい条件では、角度によらず黒石をほぼすべて見落とした。
- 盤を見失ったフレームは見落としに数えていない。
- Beam Pro の画面を撮った実機の写真（斜めから見た盤、黒 3 石）でも、旧方式は黒 0 個、新方式は 3 個すべてを黒と判定した。

**手と影**: 上の 24 パターンを 60°/45°/40° で描き、濃い影（明るさを 35〜50% に落とす）と手（肌色・暗い肌色・青い手袋の 3 種類、影つき）をランダムな位置に重ねた（各 72 フレーム）。

| | 影だけ | 手（3 種類） |
| :--- | :--- | :--- |
| 緑の濃さで判定（今の版の 1 つ前） | 誤り 2 マス | 216 フレームすべてで手を石と判定（計 930 マス） |
| 緑の割合 + 手の検出（今の版） | 誤り 0 | 216 フレームすべてで手を検出し、フレームを捨てた |

- 手も影もない 144 フレーム（90°/45°/35°）で、今の版の誤りは 0、手の誤検出も 0。35° で盤を 2 回見失った。
- 実機の写真でも、黒 3 石をすべて黒と判定し、手の誤検出はなかった。

**実機の録画（2026-11-29）**: グラスの録画から 2 フレーム（黒 3 石、手なし／手あり）を取り出し、認識と同じ 640 幅に縮めて、C++ と同じ手順の Python 版で確かめた。右の列が今の版（マス目の合わせ直し、段ごとの緑の基準、暗い方 30% の輝度、手の条件 −15、盤のまわりの手）。

| 試したこと | 1 つ前の版 | 今の版 |
| :--- | :--- | :--- |
| 黒石を奥の段（1〜7 段目）へ移す: 周りの盤との明るさの比（白は 1.3 超） | 0.70〜1.01 | 0.63〜0.81 |
| 手から離れた黒石が「手」になった回数（四隅を少しずらして 100 回） | 85 回 | 0 回 |
| 手を 625 か所に重ねて、手を検出せず誤った盤面を出した回数 | 19 回 | 0 回（手が盤のまわりにあるフレームは捨てる） |
| 録画を少しずらし、ノイズ（標準偏差 3）を足した 120 フレームで誤ったフレーム | 37 / 100 | 18 / 113 |
| 同じく、ノイズ 0 と 1.5 | 0 | 0 |
| 紙の 24 パターンの合成画像（144 フレーム） | 誤り 0、見失い 2 | 誤り 0、見失い 2 |

- ノイズ 3 で残る誤りは、四隅の検出が大きく外れたフレーム（奥の角が 20 px 以上ずれる）で、どちらの版でも起きる。ノイズ 3 は録画の圧縮ノイズにさらに足したもので、実際のカメラより厳しい。
- 盤検出の色相の上限を 85 から 95 に広げる案も試したが、枠の内側の壁（青みのある黒）まで緑に入り、四隅が 7 px ずれたので採らなかった。
- 録画は圧縮した動画なので、認識が受け取るカメラ画像と色が少し違う可能性がある。録画に白石はなく、白石は合成画像でしか確かめていない。

### 6.5 旧方式（Multi-Otsu）
`NativeOthelloRecognizer.CalibrateMultiOtsu` と `CalibrateDynamicThresholds` は、Editor の実験用ツール（`Assets/Editor/TestThresholdClustering.cs`）のために残している。実行中の判定にはもう使わない。

---

## 7. 表示と盤面ロジック

### 7.1 OthelloBoardVisualizer（`OthelloBoard_AR_Target` に付いている）
**初期化**: 親の Cube 自体のレンダラーは無効にし、子オブジェクトを生成する。
| 生成物 | 内容 |
| :--- | :--- |
| `GridLines_Container` | 天面の格子線（縦横 9 本ずつ。太さは外周 0.012、内側 0.005）、底面の 4 辺、4 隅の柱。マテリアルは外周・柱・底面に `customBoardMaterial`、内側の線に `customBoardInnerMaterial`（未設定なら外周用を使う）。 |
| `Cells_Container` | 64 マス分の白石・黒石のドット（直径約 1.6mm の球、高さ y = 0.53）。普段は非表示。黒石はシアンで表示する。 |
| `Highlights_Container` | 64 マス分の合法手ハイライト（黄色の円柱、直径約 1.4cm、y = 0.54）。表示中は `1 + 0.16·sin(6t)` の倍率で脈打つ。 |

マス (行 r, 列 c) の位置は、正規化座標で $x = -0.5 + (c+0.5)/8$、$z = +0.5 - (r+0.5)/8$。

**`UpdateBoard(DiscColor[,])`**（検出したフレームごとに呼ばれる）
1. `DataLayer.StoneData[列][行]` に、黒 = -1、白 = 1、空 = 0 として書き込む。
2. `OthelloLogic.playableStonePositions(targetTeam)` で合法手を求める（`targetTeam = 1`、**白番で固定**。手番の管理はしない）。処理時間を計測する。
3. 3D のドットとハイライトの表示を切り替える（空マスの合法手だけハイライトする）。
4. 128x128 のミニ盤面テクスチャ（1 マス 16px）を描き直す。白石は白丸、黒石は黒丸にシアンの縁、合法手は黄色の点と輪。
5. `Text_MiniBoardStatus` に `B:n W:n | Legal (WHITE): n` とキャリブレーション結果を表示する。
6. 合法手を 64bit のビットマスクにして `PerformanceLogger` に渡す。

マテリアルはシーンで割り当て済み（`customBoardInnerMaterial` だけ未設定）。未設定のものは実行時に URP/Unlit で作る。

### 7.2 OthelloLogic / DataLayer
- `DataLayer.StoneData` は static の `int[8][8]`（`[x=列][z=行]`、-1 黒 / 0 空 / 1 白）。シーンにコンポーネントとしては置かれていない。初期値はサンプル配置で、最初の `UpdateBoard` で上書きされる。
- `OthelloLogic` はシングルトン（`Awake` で `Instance` を設定）。
  - `playableStonePositions(team)`: 空マスのうち `isPlayableStone` が true のマスの一覧（`Vector2Int(x=列, y=行)`）を返す。
  - `isPlayableStone(team, x, z)`: 8 方向それぞれについて、隣が相手の石で、その先に空マスを挟まず自分の石があれば true。

### 7.3 XREALCameraPoseTracker（`Main Camera` に付いている）
- XR の `CenterEye` → `Head` → HeadMounted 特性を持つデバイス、の順に頭部デバイスを探す。見つからなければ 1 秒ごとに探し直す。
- 毎フレーム `deviceRotation` を `localRotation` に、`devicePosition` を `localPosition` にそのまま入れる（`trackRotation`・`trackPosition`・`fallbackTo3DoF` はすべて true）。
- 実機では `Start` で 6DoF への切り替えを要求する。

---

## 8. UI

### 8.1 グラス側（`Canvas_AR_Debug`、Screen Space - Camera、距離 1m）
| 要素 | 内容 |
| :--- | :--- |
| `RawImage_DebugPreview` | 認識結果の画像 |
| `Text_GlassesLog` | 画面ログ（最新 20 行） |

### 8.2 Beam Pro 側（`Canvas_BeamPro_Handheld`、Screen Space - Overlay）
| 要素 | 内容 |
| :--- | :--- |
| `RawImage_HandheldPreview` | 認識結果の画像 |
| `RawImage_OverheadView` | 俯瞰カメラの映像（`RT_OverheadView`） |
| `Text_HandheldLog` | 画面ログ（グラス側と同じ内容） |
| `RawImage_MiniBoard` / `Text_MiniBoardStatus` | 2D のミニ盤面、石数、合法手数、キャリブレーション結果 |
| `Offset_Panel_Handheld` | 位置オフセットの調整（4.6） |
| `ActionBar_Handheld` | 下表のボタン |

**ボタンとスライダー**: どれも実行時に `GameObject.Find(名前)` で探してイベントを登録する（シーン上にイベント登録はない）。
| 名前 | 動作 | 登録元 |
| :--- | :--- | :--- |
| `Btn_Toggle_YPos` / `Btn_Toggle_RotX` / `Btn_Toggle_RotZ` / `Btn_Toggle_RotY` | 軸反転の切り替え。ラベルは `INV` / `NORM`、反転中は緑 | OthelloAutoTracker |
| `Btn_Recalibrate` | 閾値の再キャリブレーションを予約する | OthelloAutoTracker |
| `Btn_OffsetMode_Horiz` / `_Board` / `_World` | オフセットの座標系を切り替える（選択中のボタンが色付きになる） | OthelloAutoTracker |
| `Btn_Offset_Quick3cm` / `Btn_Offset_Reset` | Z を -3cm にする / 今のモードの値を 0 に戻す | OthelloAutoTracker |
| `Slider_Offset_X` / `_Y` / `_Z` | -6〜+6 cm（ラベルは `Text_Offset_X/Y/Z`） | OthelloAutoTracker |
| `Btn_Toggle_PerfLog` | 性能ログの記録を開始・停止して保存する（Editor では Space キーでも可） | PerformanceLogger |

> 被験者実験では、この画面は 8.5 の実験者画面に置き換わる。上の部品はシーンに残したまま実行時だけ隠し、
> カメラ映像・俯瞰映像・ミニ盤面・ログは実験者画面の中へ移して使う。

### 8.5 実験者画面（`Experiment_System` の `ExperimentOperatorPanel`）
Beam Pro に出す実験用の画面。いまの手順を中心に置き、めったに触らない設定は「設定」の中にまとめる。
角丸のカード・ピル型のボタン・丸い十字キー・スイッチ・進行バーのデザイン（角丸は `UiRound` がコードで作った 9 スライス画像の角の大きさを合わせる）。
`ExperimentOperatorPanel` を無効にすると 8.2 の画面に戻る。

![実験者画面の 9 つの状態 (上段: 待機・位置合わせ・初期配置・実験ID・試行中 / 下段: 完了・評価・アンケート・設定)](images/beampro_console.png)

| 場所 | 内容 |
| :--- | :--- |
| 上端 | いまの状態（待機中 / 位置合わせ中 / 空盤を確認中 / 実験IDの設定中 / 試行中（紙は「紙で試行中」） / 完了 / 評価中 / アンケート中）、盤を認識できているか、「設定」ボタン |
| 中央 | 「カメラの映像」と「上から見た配置」をタブで切り替えて 1 つだけ大きく出す |
| 左下 | カメラが認識した盤（ミニ盤面と石数。全試行 空盤スタートなので最初は空）と、使うパターン（`PTN-L1-S3-A-R0-M0` と「Lv.1 単色近傍 ・ 3 手（練習）」）。実験ID・評価・アンケートの間は隠して、右下の手順カードを横いっぱいに広げる |
| 右下 | 「STEP 3 / 6 ・ 実験ID」「次: 試行」と 6 分割の進行バー、その手順でやることだけを出す |

| 手順 | 右下に出るもの |
| :--- | :--- |
| 待機中 | 使うパターンと「位置合わせを始める」（紙の条件では「紙の試行を準備する」で実験ID へ直行） |
| 位置合わせ | 丸い十字キー（奥へ・左へ・右へ・手前へ）と高さの上下（1 回 0.5cm）、いまのずれ補正、四隅の印（紫。位置合わせを始めると自動で出し、試行を始める・待機に戻ると自動で消す。ボタンで手でも切り替えられる。`autoCalibrationDots`）、「位置OK・空盤の確認へ」 |
| 空盤の確認 | 全試行 空盤スタート（初期ダミー石・オセロの初期 4 石なし）。石を置く指示は出さず、残っている石だけを「D4 黒石をとる」のように出す。全 64 マスが空なら（0.15 秒続いたら）自動で実験ID へ。「確認をとばして次へ」もある |
| 実験ID | 被験者の一覧（選ぶ・追加・⋯ メニュー）、試行番号（記録から自動。−/＋ で手直し）、条件（AR / 比較条件（紙））、パターン（‹ › で選び直せる）、実験ID（例: `S01-AR-T03`）、「試行を始める」 |
| 試行 | AR: 何手目か、次に置く場所と石の色、置き間違いの内容、「1手戻る」「認識を待たず次へ」「最初からやり直す」（2 回押し）。紙: 経過時間と使っている指示書、「完了（時間を止める）」「最初からやり直す」 |
| 完了 | かかった時間・間違いの回数・手動で進めた手の数（紙は時間だけ。間違いは「評価で入力」）。1.5 秒で自動で評価へ（`autoEvaluateDelaySec`。0 なら「評価へ」を押す） |
| 評価 | 成功 / 失敗、失敗の理由（置き間違い・認識の不具合・途中で中止・その他。任意）、紙の試行だけ「間違い数」（終わった盤面を見て、指示と違うマスの数。最初は 0、−/＋ で増減。その分メモ欄を低くする）、メモ（任意）、「記録してアンケートへ」（練習の 3 手のあとは「記録して次の試行へ」） |
| アンケート | 直後アンケート（Q1 精神的労力、9 段階）。本番（5・10・15 手）のあとだけ出し、練習（3 手）のあとはとばす。試行の結果は出さない。「回答を記録して次の試行へ」で、同じ被験者のまま次の試行の空盤の確認へ（位置合わせは飛ばす。紙なら実験ID へ） |

- メインボタンは、実験ID では被験者を選ぶまで、評価では成功か失敗かを選ぶまで、アンケートでは目盛りを選ぶまで押せない。アンケートの目盛りは最初どこも選ばれていない。
- 状態管理は、開始前チェックがそろったら `Setup` 状態（実験ID）で止まり、`StartTrial` で試行を始める（`ExperimentController.requireSetupBeforeRunning`、既定オン）。`Setup` の間に盤の石が動いたら（0.4 秒続いたら）空盤の確認に戻る。確認を飛ばした場合は見ない。グラスには、空盤の確認中は何も出さない（初期配置の目印と「初期配置 あと n」は出さない。試行中の「1 / 5」と「完了」だけ）。
- 確定までの待ち時間の扱い（`ExperimentStateMachine`。値は `ExperimentController` の Inspector で変えられる）:
  - **正解**（指示どおりに置いた）は 0.15 秒（`correctDebounceSec`）続いたら確定し、ほぼ間を置かずに次の手へ進む。空盤の確認も同じ。
  - 1 手ごとの所要時間と総作業時間は、確定した時刻ではなく、**正解を最初に見た時刻**（T_first_detect）で測る。1 手の時間 = その手を最初に見た時刻 − 前の手を最初に見た時刻（1 手目は試行の開始から）、総作業時間 = 最後の手を最初に見た時刻 − 試行の開始。待ち時間の長さは記録される時間に影響しない。
  - **誤り**は、同じマスが同じ色で食い違ったまま 0.4 秒（`errorDebounceSec`）続いたときだけ数える。間違えた石が残っている間は、赤いリングを点滅させ、正しく直すまで次の手へ進まない。動く手や影で食い違うマスが入れ替わり続ける間は数え直しになる。
  - 認識した盤面が 0.25 秒（`MaxFrameGapSec`）より長く届かなかったら（盤を見失った、手がかかったフレームを捨てた）、正解も誤りも待ち時間を数え直す。見えていない間に待ち時間が過ぎて、次の 1 フレームで確定してしまうのを防ぐ。正解を最初に見た時刻（T_first_detect）はそのまま残す。
- 空盤の確認・実験ID の間にパターンを変えると、位置合わせは済んだものとして新しいパターンの空盤の確認からやり直す。位置合わせ中・試行中は変えられない。
- 被験者の ⋯ メニュー: 名前を変更、情報を編集（年齢・性別・利き目・視力矯正・XR の経験・メモ。どれも任意）、この人の記録を見る（試行番号・条件・パターン・時間・間違い・成否）、削除（2 回押し。一覧から隠すだけで、CSV の記録は残す）。

**記録**（`ExperimentLogger` の出力フォルダ。実機は `Application.persistentDataPath/ExperimentLogs`）:

| ファイル | 書くとき | 内容 |
| :--- | :--- | :--- |
| `{被験者}_{条件}_o{試行番号}_{パターン}_{日時}.csv` | 試行の完了時 | 1 行 = 1 手順（従来どおり。末尾に `experiment_id` 列を追加） |
| `trial_summary.csv` | 試行の完了時（紙の試行は評価を記録したとき） | 1 行 = 1 試行（従来どおり。`order` は試行番号、末尾に `experiment_id`）。試行番号はこのファイルのその被験者の行数 + 1 |
| `evaluations.csv` | 「記録してアンケートへ」（紙の試行の `total_errors` は評価で入れた間違い数） | 実験ID・被験者 ID と名前・条件・試行番号・パターン・時間・間違い・手動で進めた数・`result`（success / fail）・`fail_reason`・`memo`・完了と評価の日時・`video_file`（録画のファイル名） |
| `questionnaire.csv` | 回答を記録したとき | 1 行 = 1 問。実験ID・被験者・条件・試行番号・パターン・`question_id`・`answer`・`answer_label`・`answer_time_sec`（問いを出してから記録まで）・回答日時 |
| `subjects.csv` | 被験者の追加・編集・削除 | ID（S01 から自動）・名前・年齢など・作成日時・`deleted` |

- 列を足す前の古い `trial_summary.csv` は `trial_summary_before_{日時}.csv` に名前を変えて残し（消さない）、試行番号を数えるときは両方を読む。
- 直後アンケートの質問は `Assets/Experiment/Resources/ExperimentQuestionnaire.json` で定義する（`**` で囲んだ部分は強調表示）。出力フォルダに同じ名前の JSON を置くと、そちらを優先する。質問を増やすと、アンケートの手順で順に出る。
- 条件の選択肢（既定 `AR` / `PAPER`。画面では「比較条件（紙）」）と失敗の理由は `ExperimentOperatorPanel` のインスペクターで変えられる。`PAPER`（または「紙」「比較」を含む名前）は紙の比較条件として扱う。

**パターンと試行の順番**:
- パターンは紙ジェネレーターの出力 `Assets/StreamingAssets/Instructions/paper_trials_standard24.json`（24 枚。トップレベルが配列で、1 手は `{"c": 列, "r": 行, "col": "B"/"W"}`）をそのまま読む。座標は紙と同じ（`c=3, r=2` は D3）。難易度は Lv.1 単色近傍 / Lv.2 単色分散 / Lv.3 2色分散、四隅（A1・H1・A8・H8）は使わない。初期石はなく、全試行 空盤スタート。
- 試行が終わると、同じ難易度・セットの中で「練習 3 手 → 本番 5 手 → 10 手 → 15 手」の順に次のパターンへ自動で切り替わる。15 手の次は同じセットの次の難易度の 3 手。実験ID の手順の ‹ › で選び直せる。
- 条件の順番（AR→紙 / 紙→AR）は、最初の試行の前に実験ID の手順で条件を選んで決める。一つの条件で Lv.3 の 15 手を終えると、その被験者がまだやっていない条件へ自動で切り替わり、別のセットの Lv.1 練習 3 手から始まる（`ExperimentOperator.Conditions`。セット A で終えたらセット B）。紙へ移るときは実験ID の手順へ、AR へ戻るときは位置合わせから。両方の条件を終えていれば切り替えない（記録 `trial_summary*.csv` とこの起動中の試行で判断する）。

**比較条件（紙）**（被験者はグラスを外して紙の指示書で置く）:
- カメラの認識と空盤の確認は使わない（状態管理の `ManualTiming`。認識した盤面は無視する）。位置合わせもとばして、待機 → 実験ID → 試行 → 完了 → 評価 → アンケートの順に進む。
- 「開始（時間を測る）」から「完了（時間を止める）」までの時間を記録する。手順ごとの記録はない。
- 間違い数は、実験者が評価の画面で、終わった盤面を見て入れる（直されずに残った間違いの数）。`trial_summary.csv` と `evaluations.csv` の `total_errors` に入り、`trial_summary.csv` の `note` は `manual timing (errors counted on the final board)`。
- そのため、紙の試行は完了時ではなく、評価を記録したときに `trial_summary.csv` へ書く（`ExperimentLogRecorder.DeferManualTrials`。`ExperimentOperator` に渡すと有効になる）。評価を記録せずに次の試行を始めたり、アプリを閉じたりしたときは、間違い数なし（`total_errors` 0、`note` は `manual timing (errors not measured)`）のまま書くので、記録は失われない。
- グラスの表示と録画はしない。紙から AR に戻すと、グラスをかけ直すので位置合わせから始める。試行中は条件を変えられない。

**グラス画面の録画**（`ExperimentRecordingController` と、実機用の `XrealGlassesRecorder`。XREAL SDK の `XREALVideoCapture` を使う）:
- 試行を始めたら録画を始め、完了したら止めて、`ExperimentLogs/videos/{実験ID}.mp4` に保存する。1手戻る・認識を待たず次へでは止めない。試行を中断したとき（やり直しなど）は止めて、途中までを `{実験ID}_reset.mp4` で残す。同じ名前があれば `_2` を付ける。
- 録るもの: 見えている景色（グラスのカメラ映像に AR 表示を重ねる。SDK の `Blend`）/ AR 表示だけ（`VirtualOnly`）/ カメラ映像だけ（`CameraOnly`）。合成を頼んでもカメラを開けないときは SDK が自動で AR 表示だけにし、完了の画面に橙色で知らせる。画質は標準 720p / 高 1080p（どちらも 30fps、ビットレートは SDK の既定 10.24 Mbps）。音声は録らない。
- 試行中は上部バーに「録画中 0:12」（始められなかったときは橙色の「録画できません」。試行は続ける）、完了の画面に「録画を保存しました {ファイル名} {長さ}」、評価の画面の要約に「録画あり」を出す。被験者のグラスには何も出さない。
- 設定（録画する / 録るもの / 画質）は端末に保存する（PlayerPrefs）。設定シートに保存先と本体の空き容量（今のビットレートで何時間分か。1 時間を切ると橙色）を出す。エディタでは録画できない。

**設定**（右上の「設定」で開く。スクロールできる。開いている間はそのボタンが「閉じる」になる）:
- 実験の準備: パターンの切り替え（被験者・条件・試行番号は実験ID の手順で決める）。
- 位置合わせ: 動かす向きの基準（自分から見た向き / 盤の向き / 部屋の向き。8.2 の水平視線 / 盤面基準 / 絶対座標）、左右・奥・手前・高さのスライダー（±6cm）、「手前に 3cm ずらす」「ずれを 0 に戻す」。
- グラスの動きの向き: 上下に動かしたとき（Y-Pos）、上下を向いたとき（Rot-X）、左右を向いたとき（Rot-Y）、首をかしげたとき（Rot-Z）を「逆にする」のスイッチで切り替える。
- 認識と記録: 「石の白黒の見分けをやり直す」（`Btn_Recalibrate` と同じ）、動作の記録のスイッチ（`Btn_Toggle_PerfLog` と同じ）。
- グラス画面の録画: 試行中に録画するか、録るもの、画質、保存先と本体の空き。
- 記録の保存先: 上の CSV を書くフォルダ。
- テスト用の盤: Editor のときだけ出る、モック盤面の操作。
- ログと詳しい状態。

トラッカーへの操作は `OthelloTrackerOffsetAdjuster`（`IBoardOffsetAdjuster` と `ITrackingSettings` を実装）を通して行う。

### 8.3 画面ログ（CustomScreenLogger）
- シングルトン。`Log`・`LogWarning`・`LogError` と、`Application.logMessageReceivedThreaded` で受け取った Unity のログを、最大 20 行のリングバッファに溜める。
- 各行は `[LOG]`・`[WARN]`・`[ERR]` と時刻 `HH:mm:ss` を付けて色分けし、`Text_GlassesLog` と `Text_HandheldLog` の両方に表示する。

### 8.4 性能ログ（PerformanceLogger）
記録中は毎フレーム 1 行をメモリに溜め、停止時（アプリの一時停止・終了時も）に CSV として保存する。
- **保存先**: 実機は `Application.persistentDataPath`、Editor は `<プロジェクト>/Exports`。ファイル名は `performance_log_yyyyMMdd_HHmmss.csv`、文字コードは UTF-8。
- **列（13 項目）**: `Timestamp`（UTC）, `FrameCount`, `CurrentFPS`（直近 1 秒の平均）, `Latency_Total_ms`, `Latency_Capture_ms`, `Latency_Recognition_ms`, `Latency_Algorithm_ms`（合法手計算）, `Latency_Render_ms`（3D 表示とミニ盤面）, `Head_Distance_cm`（カメラと盤の距離）, `Head_Angle_deg`（盤の法線とカメラ方向のなす角）, `Tracking_Offset_mm`（今のオフセットの大きさ）, `Move_Flicker_Count_1s`（直近 1 秒で合法手が変わった回数）, `Algorithm_Accuracy_Flag`（目視で手入力する欄。常に空）。

---

## 9. 永続化データ（PlayerPrefs）
| キー | 内容 |
| :--- | :--- |
| `OthelloAR_OffsetMode` | オフセットの座標系（0 = 水平視線、1 = 盤、2 = ワールド） |
| `OthelloAR_HorizOffset_X/Y/Z` | 水平視線系のオフセット (m) |
| `OthelloAR_BoardOffset_X/Y/Z` | 盤ローカル系のオフセット (m) |
| `OthelloAR_WorldOffset_X/Y/Z` | ワールド系のオフセット (m) |

軸反転と閾値は保存しない（起動のたびに初期値に戻る）。

---

## 10. Editor で実行したときの動き
- WebCam がなければフレームは処理されない（盤の検出・表示の更新は起きない）。AR の盤はカメラ前方 0.6m に置かれたまま。
- WebCam があれば、映像の中身に関係なく、**決められた盤面**（黒 (2,3)、白 (5,4) の 2 石だけ）と画像の 15% 内側の 4 隅を返す。姿勢は C# の PnP で計算される。
- 判定基準（`TryGetLastJudgeInfo`）は取得できないので、ミニ盤面の下の判定基準の表示は空のまま。
- XREAL 関連の API（6DoF 切り替え、RGB カメラ、内部パラメータ）は呼ばれない。

---

## 11. 既知の制約と注意点
1. **ビルドでシーンが作り直される**: Build > Build Android (Othello Auto Tracker) は `OthelloARDebugSetup.SetupScene()` でシーンを生成し直してから保存する。シーンを手で直した内容は消えるので、変更は生成スクリプトに入れる必要がある。
2. **UI は名前で探している**: ボタン・スライダー・ラベルは `GameObject.Find` で探すので、名前を変えると動かなくなる。
3. **色の付いていない手袋や袖は見分けられない**: 手の検出は「赤や青が強い」ことで見分けるので、白・灰・黒の手袋や袖がマスにかかると石と判定される。この場合も、実験の判定は「同じ食い違いが 0.4 秒続いたときだけ誤り」なので、動いている間は数えない。
4. **「輝度」は RGB の平均**: 旧版の仕様書は HSV の V（明度）と書いていたが、実装は BGR 3 チャンネルの平均で、白黒の判定にもこの値を使う。
5. **合法手は白番だけ**: 手番や石を返す処理はなく、表示しているのは常に「今の盤面で白が置けるマス」。
6. **トラッキング喪失時**: AR の盤と石の表示は最後に検出した状態のまま残る。
7. **6DoF 切り替えを 2 か所で要求している**: `OthelloAutoTracker` と `XREALCameraPoseTracker` の両方が `SwitchTrackingTypeAsync(MODE_6DOF)` を呼ぶ。
8. **石が固まりすぎないこと**: 盤の緑の基準に、その段と前後の段のマスの上位 25% の値を使うので、隣り合う 3 段（24 マス）で石が 18 個以上、端の 2 段（16 マス）で 12 個以上になると、基準が石の値になり判定が崩れる。実験のパターンは最大 15 石なので、まず起きない。
9. **盤の上や枠の肌色の物**: 盤の内側と外周 0.4 マス（枠のあたり）に肌色や青い物があると、手があるとみなしてフレームを捨て続ける。ミニ盤面の下の `near` 表示で分かる。盤の外に置いた物は範囲に入らないが、枠に触れるほど近い物は入ることがある。
10. **盤の線が見えないとき**: 遠い・ぼけているなどで線が見えないと、マス目は緑の輪郭のまま（`grid -` と表示）になり、斜めから見たときの奥の段のずれが残る。

---

## 12. 本書の対象外
本シーンに含まれない次のものは扱わない。
- 他のシーン（`ARBoardTestScene`、`Othello3DARScene`、`SampleScene`、`SimpleARScene`、OpenCV デモシーン）とその専用スクリプト（`AROthelloBoardTestController`、`AndroidOpenCvDemoController`、`SimpleARDiagnostics`、`Simulator_manager` など）
- Editor 用のテスト・シーン生成ツール（`TestThresholdClustering`、`Create*Scene`、`OthelloARDebugSetup` の中身）。ビルドの流れとの関係は 1.4 と 11 章でのみ触れる。
- 今後の拡張案（彩度を加えた 2 次元クラスタリング、時系列平滑化など）
