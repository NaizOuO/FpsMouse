# FpsMouse 2（筆電單機版，測試中）

讓 DeskIn 遠端時也能正常玩 FPS。只在筆電上執行；主機只需要 DeskIn，不用裝任何東西，也不用 Tailscale。

## 原理

DeskIn 傳給主機的是「游標在哪個座標」。FPS 會把游標鎖在畫面中間，把座標當成「離中心多遠」，所以視角會一直轉。

FpsMouse 2 在筆電上接住滑鼠，把每次移動改成「畫面中心 + 這次的位移」再交給 DeskIn。遊戲算出來的就剛好是這次的位移。

前提是遊戲用「離中心多遠」計算視角。如果遊戲直接讀取原始輸入（raw input），這個方法無效。

## 使用

1. 主機不要執行 FpsMouse，舊版也要結束。
2. 筆電執行 `FpsMouse2.exe`。
3. DeskIn 連上主機，切成全螢幕，進遊戲。
4. 可以轉視角時按 `F8` 開啟；要用游標（背包、選單）時再按 `F8` 關閉。

| 按鍵 | 效果 |
|---|---|
| `F8` | 開／關（只有 DeskIn 在最前面時有效） |
| `Ctrl+Alt+方向鍵` | 開啟時視角會自己飄，用這個微調中心 |
| `Ctrl+Alt+Del` | 保險用，一定會放開滑鼠 |

`FpsMouse2.ini`（微調後才會產生）可改 `speed`（靈敏度倍率）和 `remotew`／`remoteh`（主機解析度，預設 1920x1080）。

`FpsMouse2.log` 只記錄視窗大小、游標是否隱藏和事件數量，不記錄按鍵或位置。

## 自己編譯

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1 -Test
```

`bin\Tests.exe --live` 會多做實機測試，過程中會控制滑鼠約 6 秒。
