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

回到「擴充功能 → 可用的」，搜尋 **Media Clue**、點安裝，依提示重啟 Jellyfin。開啟插件設定後，填入 AI API URL 和金鑰，載入模型清單或手動輸入模型 ID，再按「測試網搜」。成功後啟用並儲存。

Jellyfin 的網址和原本的 App 可繼續使用。AI API 需提供支援 `web_search` 工具的 Responses 介面。管理員可從插件頁停用或解除安裝，依提示重啟。

## 搜尋

用 `AI `、`AI:` 或 `AI：` 開頭可指定網搜。開啟自動辨識時，插件會辨認問號、常見問句和片頭曲線索，例如「有一部片是太空人在火星種馬鈴薯」、「星際信號的片頭曲」和「星際信號OP」。一般問句至少需 8 個字元，接在作品名稱後的 OP 或 ED 也適用於短句。館藏有完整名稱命中時，自動模式優先使用原生搜尋。

設定頁依 Jellyfin 的介面語言顯示英文、繁體中文或簡體中文，其他介面語言會顯示英文。

一般片名搜尋走原有流程。網搜服務逾時或回應不支援網搜時，原有的搜尋結果仍可使用。OP 或 ED 網搜會查證各季歌曲，再把館藏中配對成功的曲目放進原生搜尋結果。網搜預設不限時，選填的時間上限以秒為單位，0 表示不限。設定上限時，它只限制搜尋畫面等待的時間：逾時後網搜會在背景繼續完成（最長為上限的 10 倍，介於 60 秒到 1 小時），再搜尋同一線索即可直接看到結果。同一線索重讀會沿用已處理的結果，一般作品的辨識結果由所有帳號共用；失敗的結果約 2 分鐘後會重新嘗試。

辨識電影、影集或一般歌曲時，插件會先請模型憑自身知識回答，館藏有配對成功的項目就直接顯示，不必網搜；沒有配對時才進行網搜。OP 或 ED 若館藏有相關專輯，會先請模型憑知識判斷這些曲目是否為該作品的片頭或片尾曲，配對成功就先顯示；完整的逐季網搜查證同時在背景進行，下次搜尋同一線索會改用查證後的清單。邊打字邊搜尋時，自動辨識會等輸入停頓約 1 秒才開始；同一裝置換成新線索後，舊線索不會再送出，沒有人在等的舊搜尋也會停止。

## 資料流向

動漫 OP／ED 搜尋若辨認出作品名稱，會先在目前帳號可見的音樂館藏找相關專輯，最多將 16 首曲目的名稱、歌手與專輯名連同線索送給設定的 AI 服務。AI 使用公開來源核對片頭／片尾分類、原文與各地發行名稱，Jellyfin 再用登入者權限核對並顯示配對曲目。影集館內的搜尋只會顯示影集與集數。找主題曲時可選「使用全局搜尋重試」，或在音樂館內搜尋。

AI 金鑰由管理員在伺服器的插件設定儲存，設定頁只顯示是否已儲存。

排查搜尋時，可在 Jellyfin 的伺服器日誌用 Media Clue 查詢識別碼核對 App、請求範圍、網搜開始或快取、候選數、館藏命中數與取消狀態。插件的這些日誌欄位不含輸入文字、館藏曲名、使用者名稱或金鑰。

## 建置與發行

GitHub Actions 負責編譯、檢查與封裝。每次主分支更新會產生可供測試的 ZIP 與清單。維護者可在確認測試結果後手動執行發行工作流程。

## English

1. Add the [repository URL above](#安裝) in your Jellyfin dashboard. Open the plugin catalog, install **Media Clue**, and restart when prompted. Use the same repository URL for future updates.
2. In the plugin settings, enter the AI API base URL and key. Load the model list or enter a model ID. Select **Test web search**. After the test succeeds, enable AI web search and save.
3. Use a clue in Jellyfin search such as `opening theme for Orbit Signal` or `Orbit Signal OP`. Start with `AI ` or `AI:` to explicitly request a web search. Automatic detection recognizes questions and theme-song clues and gives exact library titles priority. Theme searches verify opening or ending songs across aired seasons and show matching library tracks in native results. Web search has no time limit by default. You can optionally set one in seconds, using 0 for unlimited. A limit only bounds how long a search waits: the web search keeps running in the background, up to ten times the limit (60 seconds to 1 hour), and searching the same clue again shows its result. Reloading the same search reuses its outcome, and outcomes for movies, series and ordinary songs are shared across accounts. Failed searches are retried after about two minutes. For those clues, Media Clue first asks the model to answer from its own knowledge and skips web search when that answer matches your library. For theme songs with related albums in your library, the model first classifies those tracks from its own knowledge and shows matches right away, while the complete web verification runs in the background. The next search for the clue uses the verified list. Automatic detection waits for a short pause in typing, and once a device moves on to a new clue, its earlier clue is skipped and an unneeded background search is stopped.

The AI provider must offer a Responses API with the `web_search` tool. The settings page follows Jellyfin’s display language for English, Traditional Chinese, and Simplified Chinese. Other interface languages use English.

For an OP or ED clue with a recognizable series title, Media Clue first finds related albums visible to the current user. It sends up to 16 track names, artist credits, and album names with the clue to the configured AI provider. The provider verifies theme roles and localized release names from public sources. Jellyfin checks the actual matches using the current user’s permissions. Search within a TV library returns series and episodes. Use **Retry with global search** or search within a music library to find songs. The key is saved in the server’s plugin settings.

For troubleshooting, use the Media Clue search reference in Jellyfin’s server log to correlate the app, search scope, start or reuse of web search, candidate and library match counts, and canceled requests. These plugin log fields omit search text, library titles, usernames, and credentials.
