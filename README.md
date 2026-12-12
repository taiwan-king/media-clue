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

在原本的 Jellyfin 搜尋框輸入片名、歌名或描述，例如「吃果實的動畫」或「無職轉生第二季 ED」。原生搜尋有結果時直接顯示。找不到時，伺服器收到的文字停留 5 秒就會詢問 AI。同一裝置改字會重新計時。有效快取可立即使用。

### 讓 AI 查詢館藏

在插件設定勾選「允許 AI 查詢館藏（Function Calling）」並儲存。這個選項預設關閉，開啟前請確認願意將候選媒體資料交給設定的 AI 服務。模型需支援 Responses API 的自訂函式和網搜。設定頁的「測試網搜」只檢查網搜。

1. AI 依線索提出一次 `search_library` 查詢，最多 6 個片名、歌名或關鍵詞，例如「果實」和可能的外語片名。
2. 插件以登入帳號的權限，在原搜尋範圍內查找電影、影集或歌曲。每個詞最多取 8 筆，整次函式回傳最多 24 筆，欄位包括清單序號、媒體類型、名稱、原名、年份、歌手和專輯。插件不會上傳整份資料庫、檔案路徑、帳號或館藏 ID。
3. AI 參考這份清單，以公開網頁查證作品與譯名。模型可用清單序號指出對應的館藏。歌曲的序號由伺服器對回實際曲目。即使候選清單為空，仍會網搜，插件再用查證後的別名與識別碼搜尋一次。服務拒絕第一輪函式呼叫或參數無效時，插件改用原有網搜。
4. 每次顯示前都重新核對帳號權限、搜尋範圍和媒體類型。結果直接出現在 Jellyfin 的原生搜尋頁。影集館內只顯示影集與集數，找歌曲請用全局搜尋或音樂館。

同一帳號、同一館藏範圍和相同線索的各分類共用一次查詢流程。一次成功的函式查詢與網搜需要兩輪 AI 請求。核對電影與影集時，年份只協助排列同名版本。歌曲核對錄音識別碼，或比對曲名與演出者等資訊。AI 可從 TMDB、IMDb、MusicBrainz、官方發行資訊等來源查證原名、譯名和錄音版本。指定 OP、ED、季別或上、下半季時，插件會依曲目分類與可取得的季別資訊篩選。

電影與影集在網搜確認館藏後，可只回傳本輪的臨時序號和公開來源。插件用當次清單還原名稱與年份。沒有相符序號時仍可使用原名、別名與識別碼。歌曲仍核對曲名與歌手，主題曲另核對季別與片頭、片尾用途。

若服務提供串流，網搜完成事件之後，每收到一筆完整且有來源的候選，插件便可先在原帳號及搜尋範圍內查找對應名稱。已指定錄音的歌曲直接沿用批次核對。正式網搜結果會等完整回覆通過驗證後才回傳及寫入快取。搜尋時間依服務與線索而異，無法保證在 25 秒內完成。

### 純符號歌名與短作品名

- 直接輸入「＄・￥・€」或「!?」這類純符號歌名時，插件會在目前帳號可見的音樂範圍內核對曲目。命中時直接顯示，查無曲目時沿用一般 AI 搜尋流程。搜尋時可使用全形或半形符號。符號順序不同的曲名會分開處理，直接搜歌名時可能找到多位歌手的同名錄音。
- 問主題曲時，可以輸入「FX片尾曲」、「星海的片頭曲」或「86 ED」。搜尋相關專輯時，兩字線索可以出現在名稱中的任何位置，也可以連著其他英文字母。插件再用 AI 回傳的歌曲資料配對。英文縮寫與 OP、ED 之間請留空格。
- AI 的歌曲候選仍須通過歌手、版本與權限檢查。已快取的候選即使沒有指定錄音編號，也會使用目前的館藏重新核對符號歌名。

### 快速結果和資料流向

- 開啟館藏查詢時，一般線索依序完成函式查詢與網搜，不另外請模型做知識判斷。
- 關閉館藏查詢時，一般線索先用模型知識辨認，未命中再網搜。
- 兩種模式搜尋 OP 或 ED 時，插件若能辨認作品名，可先以相關專輯和單曲做快速判斷，另外將最多 24 首歌的曲名、歌手和專輯交給 AI。AI 可用清單序號挑出對應曲目，省略序號時可依唯一相符的曲名辨認。插件會重新核對曲名、權限與範圍，保留缺少歌手標籤的已選曲目，排除歌手或錄音識別碼明確衝突的版本。
- 逐季網搜在背景進行，網搜曲目須附公開來源。後續搜尋優先採用已查證的命中結果。若網搜失敗、沒有合格曲目或在該分類找不到館藏，插件會再用同帳號可用的快速清單核對，這一步不會另發 AI 請求。
- 設定頁支援繁體中文、簡體中文和英文，其他語系顯示英文。AI 金鑰由伺服器保存，設定頁只顯示是否已儲存。

### 等待時間、快取與排查

AI 等待時間預設為 0，插件不主動限制前景等待時間。選填的上限從開始詢問 AI 起算，超過後背景仍可繼續。AI 請求的保護上限為設定值的 10 倍，介於 60 秒至 1 小時，未設上限時為 15 分鐘。用戶端也可能自行逾時。同時最多處理 3 個網搜流程。「推理強度」和「網搜內容量」需服務支援。

成功的網搜和一般知識判斷清單會存入插件資料夾，保留 30 天，重啟後仍可使用。主題曲快速清單僅存於記憶體，最長 30 天，重啟後清除。空清單只在記憶體保留 10 分鐘，失敗約 2 分鐘。啟用館藏查詢後，查證結果會按帳號與搜尋範圍隔離。未使用館藏資料的快速判斷與一般網搜結果可跨帳號共用。改用其他 API 網址、模型或館藏查詢模式時會分開使用查證快取。

### 查看搜尋進度

設定頁「最近的 AI 線索」在記憶體保留最近 50 次搜尋，伺服器重啟後清空。啟動 AI 或使用快取時就建立紀錄。同帳號、裝置、範圍與輸入批次在兩秒內開始的分類請求共用一列。設定頁開啟期間每五秒更新，也可按「重新整理」。更新清單只讀紀錄，不會再問 AI。可以清除單筆或全部快取。

- **AI 耗時**從 AI 工作啟動算到完成，含工具查詢和等候服務的時間，不含輸入等待與最後的館藏配對。完全由快取回答時顯示「—」。共用進行中的 AI 工作不算快取命中。
- **館藏命中**按項目去重。「尚未配對」表示尚無相關分類完成核對。零筆表示已完成但沒有命中，或 AI 沒有辨識出候選。工具查到的初步清單不計入命中。
- **用戶端請求**與 AI 狀態分開。Android TV 在約 30 秒取消時標示「疑似逾時」，這是伺服器依中斷時間推估。用戶端離線後，仍在處理的 AI 可以更新候選與來源。「已回傳」指插件已回傳給伺服器，無法確認電視已顯示。官方電視 App 取消後不會自動刷新原搜尋頁。

伺服器日誌可依 Media Clue 搜尋識別碼查詢裝置、搜尋範圍、快取和配對數。主題曲日誌會依快速判斷或網搜標出被排除的候選序號及原因，例如片頭與片尾標記衝突、缺少來源、季別不符或未找到可見曲目。`search_library` 日誌提供關鍵詞數、回傳筆數與耗時，不列出搜尋文字、館藏名稱、帳號或金鑰。

## 建置與發行

GitHub Actions 負責編譯、檢查與封裝。每次主分支更新會產生可供測試的 ZIP 與清單。維護者可在確認測試結果後手動執行發行工作流程。更新說明取自合併的 PR 標題；版本號若已發布過，發行會被拒絕。

## English

1. Add the [repository URL above](#安裝) in your Jellyfin dashboard. Open the plugin catalog, install **Media Clue**, and restart when prompted. Use the same repository URL for future updates.
2. In the plugin settings, enter the AI API base URL and key. Load the model list or enter a model ID. Select **Test web search**. After the test succeeds, enable AI web search and save.
3. Use the normal Jellyfin search box. Try “animated series about eating magical fruit” or “season 2 ending theme”. Native matches and valid cache hits appear right away. On a miss, the server waits for 5 seconds of unchanged input per device before asking AI. A new clue restarts the timer.

### Optional library search

Turn on **Let AI search the library (Function Calling)** and save. It is off by default. Enable it only if you want to share candidate metadata with your AI provider. It requires custom functions and web search on the Responses API. **Test web search** checks web search only.

1. AI requests one `search_library` call with up to six title fragments, including localized names where useful.
2. The plugin searches the current user's visible movies, series or tracks within the selected library scope. It takes up to eight hits per term and returns at most 24 rows with a temporary index, kind, title, original title, year, artists and album. It does not send a full database dump, paths, user names or Jellyfin IDs.
3. AI uses these rows and public web evidence to identify the work or recording. It can select a verified local name by index. An empty list still leads to web verification and a fresh lookup by verified names and provider IDs. If the initial tool request is rejected or invalid, the plugin falls back to regular web search.
4. Jellyfin rechecks access, scope and media type on every search. Movies and series are separate. Year ranks editions. Songs use recording IDs or title and performer metadata. Sources can include TMDB, IMDb, MusicBrainz and official release pages. Theme checks distinguish OP from ED and use available season and part information. Use global or music search to find songs when a TV library only shows series and episodes.

A successful tool and web verification sequence takes two AI requests. Category requests for the same account, scope and clue share this work. With the tool off, ordinary clues use model knowledge first and web search on a miss. With the tool on, ordinary clues go directly through the library and web checks without a separate knowledge request. For recognizable theme clues, either mode can also send up to 24 related track titles, artists and albums for a quick check. The server maps temporary indexes back to tracks and can resolve a unique matching title if the index is omitted. It checks the current user's access, scope and track title again. A selected track can lack artist tags, but a conflicting performer or recording ID disqualifies a match.

Web verification continues in the background and requires a public source for each theme. Subsequent searches prefer verified matches. On error, an empty list or no visible match for the requested category, the plugin checks the user's cached quick list again without another AI request.

For a verified movie or series, the model can return just a temporary index and public source. The plugin resolves it against the same lookup. Unmatched candidates still use alternate titles and provider identifiers. Songs retain title and artist checks. After a completed web search event, complete, sourced candidates can start scoped title lookups as the response streams. Indexed recordings use the existing batched check. Final validation still precedes publishing and caching the web answer. Provider latency varies and a 25-second response cannot be guaranteed.

### Symbol-only tracks and short work names

- Enter a literal title such as `＄・￥・€` or `!?` for a local audio lookup within the current user's library scope. A local match appears immediately. A miss follows the normal AI search flow. Full-width and half-width forms match, while symbol order matters. A direct title search may return recordings by different singers.
- For theme songs, try `FX片尾曲` or `86 ED`. A short clue can appear anywhere in a title, including inside a longer word. The plugin checks the resulting tracks against the song identified by AI. Separate Latin initials and OP or ED with a space.
- AI matches retain performer, recording and access checks. Cached candidates without a track ID are checked against the current library using the same symbol matching rules.

### Timing and troubleshooting

The default search wait of 0 is unlimited. An optional limit starts when AI processing begins. Background work can continue after that wait. Individual AI requests have a safety limit of ten times the setting, bounded to 60 seconds through one hour, or 15 minutes when unset. Clients may time out independently. Up to three web searches run at once. Reasoning effort and search context size depend on provider support.

Successful web and ordinary knowledge answers persist for 30 days. Quick theme lists stay in memory for up to 30 days and are cleared on restart. Empty answers stay in memory for 10 minutes and errors for about two minutes. Tool-assisted outcomes are isolated by account and library scope. Knowledge and ordinary web answers that use no library data can be shared. Changing the API URL, model or library tool mode selects separate verification results.

### Search progress

**Recent AI clues** keeps 50 searches in memory until restart. A row appears when work starts or a cached answer is used. Category requests starting within two seconds for the same viewer, device, scope and input burst share one row. The open settings page refreshes every five seconds without sending AI requests. You can also refresh manually or clear one or all cached results.

- **AI time** measures shared work including tool calls and service waits. It excludes the typing delay and final library matching. A cache hit shows a dash. Joining ongoing work counts as a miss.
- **Library matches** counts distinct items. “Not matched yet” means the relevant comparison has not completed. Zero means no matching item or no identified candidate. Tool suggestions do not count as matches.
- **Client request** is separate from AI status. “Likely timed out” is an estimate based on Android TV canceling around 30 seconds. Continuing background work can still update a disconnected search. “Returned” indicates the plugin returned to the server. The TV app does not automatically refresh a canceled search.

Server logs include a search reference, cache and match information. For rejected themes, they also identify the pass, candidate position and reason, such as conflicting credits, missing source, season mismatch or no visible match. The `search_library` entry reports term count, row count and elapsed time without logging titles, clues, usernames or keys. The server stores the key. Settings support English, Traditional Chinese and Simplified Chinese, with English as the fallback.
