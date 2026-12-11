# 媒體線索 · Media Clue

<img src="icon.svg" width="96" height="96" alt="Media Clue">

媒體線索讓 Jellyfin 的搜尋框接受描述。AI 會自行搜尋公開網頁以辨認電影、影集或歌曲，插件再用目前帳號的權限核對館藏。找到的項目會出現在原生搜尋結果，可直接開啟或播放。

[中文使用方式](#搜尋) · [English setup and usage](#english)

Media Clue lets you describe a movie, series, or song in Jellyfin search. It identifies what you mean from public web sources and looks for matches in your library.

## 安裝

複製下面的網址，貼到 Jellyfin **控制台 → 擴充功能 → 管理倉庫 → 新增儲存庫**。名稱可填 **Media Clue**。

Paste this URL into Jellyfin **Dashboard → Plugins → Repositories → Add Repository**. Name it **Media Clue**.

```text
https://github.com/taiwan-king/media-clue/releases/latest/download/manifest.json
```

回到「擴充功能 → 可用的」，搜尋 **Media Clue**、點安裝，依提示重啟 Jellyfin。開啟插件設定後，填入 AI API URL 和金鑰，選擇模型，按「測試網搜」。成功後啟用並儲存。

Jellyfin 的網址和原本的 App 可繼續使用。插件執行所需的 AI API 提供模型清單及支援網搜工具的 Responses 介面。管理員可從插件頁停用或解除安裝，依提示重啟。

## 搜尋

用 `AI `、`AI:` 或 `AI：` 開頭可指定網搜。開啟自動辨識時，插件會辨認問號、常見問句和片頭曲線索，例如「有一部片是太空人在火星種馬鈴薯」、「星際信號的片頭曲」和「星際信號OP」。一般問句至少需 8 個字元，接在作品名稱後的 OP 或 ED 也適用於短句。館藏有完整名稱命中時，自動模式優先使用原生搜尋。

設定頁依 Jellyfin 的介面語言顯示英文、繁體中文或簡體中文，其他介面語言會顯示英文。

一般片名搜尋走原有流程。網搜服務逾時或回應不支援網搜時，原有的搜尋結果仍可使用。OP 或 ED 網搜會按季列出查證到的歌曲。已配對的曲目會出現在原生搜尋結果。開啟搜尋彈窗的帳號可另行查看歌手及館藏狀態。網搜預設不限時，選填的時間上限以秒為單位，0 表示不限。同一線索重讀會沿用已處理的結果。

### 個人搜尋彈窗

每個 Jellyfin 帳號的搜尋彈窗預設關閉。要切換，在支援裝置訊息的 App 搜尋 `媒體線索設定`，依提示輸入一次性的 `媒體線索提示 123456` 指令，使用畫面提供的六位數字。設定會套用到同一帳號。若短時間內要再開啟設定，搜尋 `媒體線索設定!`。管理員可在插件設定控制伺服器是否允許帳號使用彈窗。

## 資料流向

網搜服務收到的是使用者輸入的線索及辨認指令。館藏核對在 Jellyfin 內以目前登入帳號的權限完成。AI 金鑰由管理員在伺服器的插件設定儲存，設定頁只顯示是否已儲存。

## 建置與發行

GitHub Actions 負責編譯、檢查與封裝。每次主分支更新會產生可供測試的 ZIP 與清單。維護者可在確認測試結果後手動執行發行工作流程。

## English

1. Add the [repository URL above](#安裝) in your Jellyfin dashboard. Open the plugin catalog, install **Media Clue**, and restart when prompted. Use the same repository URL for future updates.
2. In the plugin settings, enter the AI API base URL and key. Load the model list or enter a model ID. Select **Test web search**. After the test succeeds, enable AI web search and save.
3. Use a clue in Jellyfin search such as `opening theme for Orbit Signal` or `Orbit Signal OP`. Start with `AI ` or `AI:` to explicitly request a web search. Automatic detection recognizes questions and theme-song clues and gives exact library titles priority. Matching items appear in native results. Theme searches list verified songs by season, with credited performers and library status. Opted-in accounts can see the list in a dismissible dialog in Jellyfin Web. Matches appear in native search. Web search has no time limit by default. You can optionally set one in seconds, using 0 for unlimited. Reloading the same search reuses its outcome.

Search popups are off by default for each Jellyfin account. To change your preference, search for `Media Clue settings` in an app that supports device messages. Follow the one-time `Media Clue popup 123456` command using the displayed six-digit code. The preference follows your account. To reopen the control right away, search for `Media Clue settings!`. Administrators can decide whether accounts on the server may opt in.

The AI provider must offer a Responses API with the `web_search` tool. The settings page follows Jellyfin’s display language for English, Traditional Chinese, and Simplified Chinese. Other interface languages use English.

The AI provider receives the search clue and identification instructions. Jellyfin checks matches on the server using the current user’s library permissions. The key is saved in the server’s plugin settings.
