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

用 `AI `、`AI:`、`AI：` 或 `?` 開頭可指定網搜：模型若憑記憶找到館藏，會先顯示該結果，同時在背景以網搜查證，之後搜尋同一線索就使用查證過的結果。OP、ED 線索寫了「第二季」、「S2」、「下半」等條件時，只顯示符合該季的曲目。開啟自動辨識時，插件會辨認問號、常見問句和片頭曲線索，例如「有一部片是太空人在火星種馬鈴薯」、「星際信號的片頭曲」和「星際信號OP」。一般問句至少需 8 個字元。「吃果實動漫？」這類含描述與媒體類型的短問句，以及接在作品名稱後的 OP 或 ED，也會觸發。館藏有完整名稱命中時，自動模式優先使用原生搜尋。

設定頁依 Jellyfin 的介面語言顯示英文、繁體中文或簡體中文，其他介面語言會顯示英文。

一般片名搜尋走原有流程。辨識電影或影集時，片名或原名相符的館藏會保留在結果中。「年」及發行日期只用來優先排序同名版本。網搜服務逾時或回應不支援網搜時，原有的搜尋結果仍可使用。OP 或 ED 網搜會查證各季歌曲，再把館藏中配對成功的曲目放進原生搜尋結果。搜尋等待預設不限時，選填的上限以秒為單位，0 表示不限。上限只限制搜尋畫面等待的時間：逾時後搜尋會在背景繼續完成（最長為上限的 10 倍，介於 60 秒到 1 小時；不限時則在 AI 服務 15 分鐘沒有回應時停止），再搜尋同一線索即可直接看到結果。成功的結果會存進插件資料夾並保留 30 天，重啟 Jellyfin 後仍可沿用；AI 沒找到任何結果時不會存檔，10 分鐘後同一線索就會重新查詢；修改 API 網址和模型以外的設定不會讓結果失效。一般作品的辨識結果由所有帳號共用；失敗的結果約 2 分鐘後會重新嘗試。同時最多進行 3 個網搜，其他搜尋排隊等候，以免超過 AI 服務的速率限制。

辨識電影、影集或一般歌曲時，插件會先請模型憑自身知識回答，館藏有配對成功的項目就直接顯示，不必網搜；沒有配對時才進行網搜。OP 或 ED 若館藏有相關專輯或以作品名稱命名的曲目，會先請模型憑知識判斷這些曲目是否為該作品的片頭或片尾曲，配對成功就先顯示；完整的逐季網搜查證同時在背景進行，下次搜尋同一線索會改用查證後的清單。邊打字邊搜尋時，自動辨識會等輸入停頓約 1 秒才開始；同一裝置換成新線索後，舊線索不會再送出，沒有人在等的舊搜尋也會停止。

設定頁的「知識判斷與網搜同時開始」能讓模型不認得的作品更快找到，代價是每個線索都會多用一次網搜。「推理強度」和「網搜內容量」調低通常較快，但不是每家 AI 服務都支援。設定頁下方的「最近的 AI 線索」列出伺服器啟動後最近 50 個線索、AI 的判斷與來源、館藏命中數和耗時，只保存在記憶體。AI 判斷錯誤時，按該列的「清除結果」，下次搜尋同一線索就會重新請 AI 判斷；「清除所有 AI 結果」會清掉所有已儲存的結果。

## 資料流向

動漫 OP／ED 搜尋若辨認出作品名稱，會先在目前帳號可見的音樂館藏找相關專輯，最多將 24 首曲目（相關專輯最多 16 首，其餘為以作品名稱命名的單曲）的名稱、歌手與專輯名連同線索送給設定的 AI 服務。AI 使用公開來源核對片頭／片尾分類、原文與各地發行名稱，Jellyfin 再用登入者權限核對並顯示配對曲目。影集館內的搜尋只會顯示影集與集數。找主題曲時可選「使用全局搜尋重試」，或在音樂館內搜尋。

AI 金鑰由管理員在伺服器的插件設定儲存，設定頁只顯示是否已儲存。

排查搜尋時，可在 Jellyfin 的伺服器日誌用 Media Clue 查詢識別碼核對 App、請求範圍、網搜開始或快取、候選數、館藏命中數與取消狀態。插件的這些日誌欄位不含輸入文字、館藏曲名、使用者名稱或金鑰。

## 建置與發行

GitHub Actions 負責編譯、檢查與封裝。每次主分支更新會產生可供測試的 ZIP 與清單。維護者可在確認測試結果後手動執行發行工作流程。更新說明取自合併的 PR 標題；版本號若已發布過，發行會被拒絕。

## English

1. Add the [repository URL above](#安裝) in your Jellyfin dashboard. Open the plugin catalog, install **Media Clue**, and restart when prompted. Use the same repository URL for future updates.
2. In the plugin settings, enter the AI API base URL and key. Load the model list or enter a model ID. Select **Test web search**. After the test succeeds, enable AI web search and save.
3. Use a clue in Jellyfin search such as `opening theme for Orbit Signal` or `Orbit Signal OP`. Start with `AI `, `AI:` or `?` to explicitly request a web search. If the model already knows an answer in your library, that answer appears first while a web search verifies it in the background; later searches for the clue use the verified answer. Theme clues that name a season or half, such as `season 2`, `S2` or `part 2`, only show songs from it. Automatic detection recognizes questions, short Chinese questions that describe a work and name a media type, and theme-song clues. Exact library titles take priority. Movie and series title matches stay eligible. Production and premiere years only help rank editions of the same title. Theme searches verify opening or ending songs across aired seasons and show matching library tracks in native results. Web search has no time limit by default. You can optionally set one in seconds, using 0 for unlimited. A limit only bounds how long a search waits: the web search keeps running in the background, up to ten times the limit (60 seconds to 1 hour), or until the AI service has not answered for 15 minutes when there is no limit, and searching the same clue again shows its result. Successful outcomes are saved in the plugin folder for 30 days and survive restarts. When AI finds nothing, the answer is not saved and the clue is asked again after 10 minutes. Saving settings other than the API URL and model keeps saved outcomes. Reloading the same search reuses its outcome, and outcomes for movies, series and ordinary songs are shared across accounts. Failed searches are retried after about two minutes. At most three web searches run at once; others wait their turn. For those clues, Media Clue first asks the model to answer from its own knowledge and skips web search when that answer matches your library. For theme songs with related albums or tracks named after the work in your library, the model first classifies those tracks from its own knowledge and shows matches right away, while the complete web verification runs in the background. The next search for the clue uses the verified list. Automatic detection waits for a short pause in typing, and once a device moves on to a new clue, its earlier clue is skipped and an unneeded background search is stopped.
4. Optional settings let you start the web search together with the knowledge check, which finds unknown titles sooner but uses a web search for every clue, and lower the reasoning effort or web search context size if your provider supports them. **Recent AI clues** at the bottom of the settings page lists the last 50 clues since the server started, with what AI identified, its sources, library matches and time. The list is kept in memory only. If AI got a clue wrong, press **Clear result** on its row and the next search for that clue asks AI again; **Clear all AI results** removes every saved result.

The AI provider must offer a Responses API with the `web_search` tool. The settings page follows Jellyfin’s display language for English, Traditional Chinese, and Simplified Chinese. Other interface languages use English.

For an OP or ED clue with a recognizable series title, Media Clue first finds related albums visible to the current user. It sends up to 24 track names (up to 16 from related albums, the rest single tracks named after the work), artist credits, and album names with the clue to the configured AI provider. The provider verifies theme roles and localized release names from public sources. Jellyfin checks the actual matches using the current user’s permissions. Search within a TV library returns series and episodes. Use **Retry with global search** or search within a music library to find songs. The key is saved in the server’s plugin settings.

For troubleshooting, use the Media Clue search reference in Jellyfin’s server log to correlate the app, search scope, start or reuse of web search, candidate and library match counts, and canceled requests. These plugin log fields omit search text, library titles, usernames, and credentials.
