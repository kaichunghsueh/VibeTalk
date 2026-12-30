<p align="center">
  <img src="docs/icon.png" width="112" alt="Vibe Talk 圖示：對話框裡的命令列提示符號">
</p>

<h1 align="center">Vibe Talk</h1>

<p align="center">Windows 語音輸入工具。按一下開始說，再按一下，整理好的文字就出現在游標的位置。</p>

<p align="center">
  <img src="docs/screenshot.png" width="440" alt="Vibe Talk 的主視窗">
</p>

記事本、瀏覽器、聊天視窗，能打字的地方大多能用。支援繁體中文和中英混用。

它會去掉贅字，也會處理改口。例如：

| 你說的 | 貼上的文字 |
|---|---|
| 我想說那個，那個，明天的會議，呃，可以改到下午嗎 | 我想說明天的會議可以改到下午嗎？ |
| 就是那個報告，然後，那個，你先寄給 Jamie，然後再通知我 | 那個報告你先寄給 Jamie，然後再通知我。 |
| 把那個檔案傳給我 | 把那個檔案傳給我。 |

第三句的「那個」有意思，所以會留著。整理由 AI 模型判斷，每次結果可能略有不同。

## 安裝

需要 64 位元的 Windows，在 Windows 11 測試過。

1. 安裝 .NET 10 SDK。在 PowerShell 執行：

   ```powershell
   winget install Microsoft.DotNet.SDK.10
   ```

2. 開一個新的 PowerShell 視窗，下載並安裝：

   ```powershell
   git clone https://github.com/kaichunghsueh/VibeTalk.git
   cd VibeTalk
   powershell -ExecutionPolicy Bypass -File .\install.ps1 -AutoStart
   ```

   沒有 Git 的話，按頁面上方的「Code」→「Download ZIP」，解壓縮後在那個資料夾執行最後一行。

   `-AutoStart` 會讓程式在登入 Windows 時自動啟動，不需要的話可以拿掉。

3. 從開始功能表開啟 `VoiceInput`。

不需要系統管理員權限。

## 第一次使用

1. 在「語音服務」選一家。不想花錢的話，用預設的 Gemini。
2. 按「取得金鑰」，到該服務的網站建立 API 金鑰。用 Gemini 免費方案時，請選**沒有啟用付費**的專案。
3. 把金鑰貼回來，勾選「在這台電腦記住金鑰」。

## 每天怎麼用

1. 把游標放在要輸入的位置。
2. 按 `Ctrl + Shift + Space`，開始說話。中間停下來想沒關係，不會自動結束。
3. 說完再按一次 `Ctrl + Shift + Space`。
4. 文字出現之前，先不要點到別的地方，因為文字會貼到當時游標所在的位置。

每次最多錄 9 分鐘。作者用 Gemini 實測，說完後大約 1 到 2 秒出字，實際速度看網路和服務當時的狀況。

按視窗的 X 只會縮到右下角，快捷鍵照常可用。右下角圖示的顏色代表狀態：

| 顏色 | 狀態 |
|---|---|
| 深藍 | 待命 |
| 紅 | 錄音中 |
| 灰 | 整理中 |

左鍵點圖示會開啟視窗。右鍵可以切換「開機自動啟動」，或選「結束」完全關閉。

## 選擇語音服務

每家的金鑰分開儲存，切換時會自動帶入。

| 服務 | 費用 | 語音轉文字 | 去贅字 |
|---|---|---|---|
| **Gemini**（預設） | 有免費方案，有次數上限 | `gemini-transcribe-live-1` | `gemini-3.5-flash-lite` |
| **OpenAI** | 語音每分鐘 US$0.017，沒有免費方案 | `gpt-live-transcribe` | `gpt-6-luna` |
| **Azure** | 免費層每月 5 小時語音 | Azure 語音服務（`zh-TW`） | 自己部署的模型，選填 |
| **Muse** | 語音每小時 US$0.18 | `muse-voice-transcribe-1.0` | `muse-ember-1.1` |

價格是 2026 年 12 月查到的，去贅字的模型另外計費，實際以官網為準。

> [!NOTE]
> 日常使用只驗證過 Gemini。OpenAI、Azure 和 Muse 已確認連得上，也能正確回報金鑰錯誤，但還沒有用真的金鑰測過辨識效果。

<details>
<summary>Azure 的額外設定</summary>

- **區域或端點網址**（必填）：語音資源的區域，例如 `eastasia`；或資源的端點網址，例如 `https://名稱.cognitiveservices.azure.com/`。
- **去贅字模型部署名稱**（選填）：要填端點網址，而且同一個資源有部署文字模型才有用。建議選沒有推理功能的小模型，速度比較快。沒填時，只會在本機去掉「呃」和「那個，那個」這類明顯的贅字。

</details>

## 隱私與費用

- **錄音會離開你的電腦**，傳給你選的那一家服務。Gemini 免費方案的內容可能被用來改善 Google 的產品，所以不要用它說機密或個人資料。
- 金鑰用 Windows 內建的加密功能（DPAPI）存在本機，只有同一個 Windows 帳號能解開。取消勾選就會刪除。
- 紀錄檔只寫時間和錯誤訊息，不寫金鑰、錄音或辨識出的文字。
- 程式無法判斷你的金鑰會不會產生費用。使用付費服務前，請先到各家後台設定用量上限。
- 按視窗下方的「查看用量和額度」可以開啟該服務的用量頁面。

## 遇到問題

| 狀況 | 怎麼處理 |
|---|---|
| 文字沒有貼上 | 文字已經在剪貼簿，按 `Ctrl + V`。以系統管理員身分執行的視窗常會收不到自動貼上。 |
| 說到一半斷線 | 繼續說就好。錄音不會停，恢復連線後會補傳整段。 |
| 說完後一直連不上 | 30 秒後會顯示錯誤，並出現「重試上一段」。網路恢復後按一下，不用重講。文字會放進剪貼簿，要自己貼上。 |
| 快捷鍵沒反應 | 可能被其他程式占用。關掉那個程式後重開 Vibe Talk，或用視窗裡的「開始錄音」。 |
| 贅字沒去乾淨 | 第二道整理沒有趕上時，只會去掉明顯的贅字，狀態列會告訴你。 |
| 其他錯誤 | 按「開啟紀錄檔」，看卡在哪一步。 |

自動貼上會取代剪貼簿原本的內容。

## 更新和移除

**更新**：在右下角圖示按右鍵選「結束」，在專案資料夾執行 `git pull`，再執行一次 `powershell -ExecutionPolicy Bypass -File .\install.ps1`。金鑰和設定會保留。

**移除**：在右下角圖示的右鍵選單取消「開機自動啟動」，再選「結束」，然後刪掉這兩樣：

- `%LOCALAPPDATA%\VoiceInput` 資料夾（金鑰、設定和紀錄檔也在裡面）
- 開始功能表的 `VoiceInput` 捷徑

## 運作方式

```mermaid
flowchart LR
    A[麥克風] -->|邊說邊傳| B[語音轉文字]
    B --> C[轉成台灣繁體]
    C --> D[去贅字、修斷句]
    D --> E[貼到游標位置]
```

- **邊說邊傳**：說話時就開始上傳和辨識，所以說得久，說完後也不會等比較久。
- **去贅字有時間上限**：依文字長度最多等 1.5 到 3 秒。0.7 秒沒回應會補送一次，用先回來的結果，所以慢的時候會多用一次額度。
- **繁體轉換在本機進行**：使用 OpenCC。Azure 直接輸出繁體，會跳過這一步。
- **斷線不會漏字**：重新連線後從頭重傳。保留的錄音只放在記憶體。

## 開發

使用 C#、WPF 和 .NET 10。

```powershell
dotnet test VoiceInput.Tests
```

| 位置 | 內容 |
|---|---|
| `VoiceInput/Services/` | 四家語音服務，每家一個檔案 |
| `VoiceInput/LiveTranscriber.cs` | 錄音保存、斷線重連和時間限制，四家共用 |
| `VoiceInput/TextPolisher.cs` | 第二道去贅字 |
| `VoiceInput/FillerCleaner.cs` | 本機去贅字規則 |
| `tools/IconBuilder/` | 產生圖示 |

要加新的服務，繼承 `SpeechService`（走 WebSocket 的話繼承 `WebSocketSpeechService`），再加進 `SpeechService.All`。

改過圖示造型後，重新產生：

```powershell
dotnet run --project tools/IconBuilder -- VoiceInput/Assets
```

不要改用 PyInstaller 這類會在執行時解壓元件的單一執行檔，有些公司電腦的應用程式控制政策會封鎖它。
