import json
import os
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import Request, urlopen


SERVER = os.environ.get('MEDIA_CLUE_TEST_SERVER', 'http://127.0.0.1:8096')
FIXTURE_TITLE = 'Media Clue Orbit Fixture?'
PREMIERE_TITLE = 'Media Clue Premiere Fixture'
PREMIERE_CLUE = '吃果實動漫'
TOOL_SERIES = '吃果實的動畫'
TOOL_MUSIC = 'Nia Liston ending theme'
SYMBOL_CLUE = 'qz片尾曲'
SYMBOL_DIR = '/music/QZ星際航行/'
SYMBOL_PATHS = {f'{SYMBOL_DIR}{name}.mp3' for name in ('currency', 'reversed', 'cover', 'punctuation')}
FALLBACK_CLUES = ('亂世千金片尾曲', '亂世千金第一季ED', '亂世千金的片尾曲')
TOOL_UNSUPPORTED = 'a space traveller stranded in a distant world'
IDENTITY_CLUE = 'the academy with a bell made from starlight'
SONG_TITLE = 'Media Clue Signal Fixture'
SONG_CLUE = '星際信號的片頭曲'
RECALL_CLUE = 'astronaut who grows potatoes on Mars?'
QUICK_THEME_CLUE = '亂世千金 OP2?'
ALBUM_TITLE = '亂世千金倪亞·利斯頓 轉生為嬌弱千金的弒神武人華麗無雙錄'
ENDING_TITLE = 'Tokimeki Un, Deux, Trois♪'
OPENING_PATH = f'/music/{ALBUM_TITLE}/opening.mp3'
ENDING_PATH = f'/music/{ALBUM_TITLE}/ending.mp3'
COVER_PATH = '/music/ending-cover.mp3'
MOCK_KEY = 'media-clue-fictional-test-key'
AUTH = {'Authorization': 'MediaBrowser Client="Media Clue CI", Device="Hosted test", DeviceId="media-clue-ci", Version="0.1"'}


def field(obj, name):
    return obj.get(name, obj.get(name[0].lower() + name[1:]))


def request(path, data=None, headers=None):
    payload = json.dumps(data).encode('utf-8') if data is not None else None
    req = Request(SERVER + path, data=payload, headers={**(headers or {}), 'Content-Type': 'application/json'})
    try:
        with urlopen(req, timeout=45) as response:
            content = response.read()
            return json.loads(content) if content else None
    except HTTPError as error:
        raise RuntimeError(f'{path.split("?")[0]} returned HTTP {error.code}: {error.read(1500).decode(errors="replace")}') from error


class FakeSearch(BaseHTTPRequestHandler):
    received_clues = []
    first_request_at = {}
    started_stream = threading.Event()
    finish_stream = threading.Event()
    received_recalls = []
    tool_questions = []
    tool_rows = []

    def log_message(self, *args):
        pass

    def reply(self, data, status=200):
        content = json.dumps(data).encode('utf-8')
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(content)))
        self.end_headers()
        self.wfile.write(content)

    def do_GET(self):
        if self.path != '/v1/models' or self.headers.get('Authorization') != 'Bearer ' + MOCK_KEY:
            self.reply({'error': 'Unexpected model request'}, 401)
            return
        self.reply({'data': [{'id': 'mock-web-model'}]})

    def do_POST(self):
        if self.headers.get('Transfer-Encoding', '').lower() == 'chunked':
            chunks = []
            while size := int(self.rfile.readline().split(b';', 1)[0], 16):
                chunks.append(self.rfile.read(size))
                self.rfile.read(2)
            self.rfile.readline()
            body = b''.join(chunks)
        else:
            body = self.rfile.read(int(self.headers.get('Content-Length', '0')))
        content = json.loads(body)
        tools = content.get('tools') or []
        if tools and tools[0].get('type') == 'function':
            assert self.path == '/v1/responses' and self.headers.get('Authorization') == 'Bearer ' + MOCK_KEY
            assert tools[0]['name'] == 'search_library' and tools[0]['strict'] is True
            assert content['tool_choice'] == {'type': 'function', 'name': 'search_library'}
            assert not content['store'] and not content['stream'] and not content['parallel_tool_calls']
            question = content['input'][0]['content']
            self.tool_questions.append(question)
            kind, terms = ('song', ['Tokimeki', 'リスポーン']) if question in (TOOL_MUSIC, *FALLBACK_CLUES) else ('series', ['Premiere', 'Premiere'])
            if question == SYMBOL_CLUE:
                kind, terms = 'song', ['NoMatchingFixtureTerm']
            call = {'type': 'function_call', 'name': 'search_library', 'id': 'relay',
                    'arguments': json.dumps({'kind': kind, 'terms': terms})}
            if question == TOOL_MUSIC:
                call['call_id'] = 'native'
            if question == TOOL_UNSUPPORTED:
                self.reply({'error': 'Functions unavailable'}, 400)
                return
            self.reply({'output': [call]})
            return
        if self.path == '/v1/responses' and 'tools' not in content and 'stream' not in content:
            if self.headers.get('Authorization') != 'Bearer ' + MOCK_KEY or content.get('model') != 'mock-web-model':
                self.reply({'error': 'Unexpected knowledge request'}, 400)
                return
            raw = content['input']
            self.received_recalls.append(raw)
            question = json.loads(raw)['question'] if raw.startswith('{') else raw
            self.first_request_at.setdefault(question, time.monotonic())
            if question == RECALL_CLUE:
                known = [{'kind': 'movie', 'title': FIXTURE_TITLE, 'year': 2015}]
            elif question in FALLBACK_CLUES:
                hints = json.loads(raw)['libraryCandidates']
                assert all(set(hint) == {'index', 'title', 'artists', 'album'} for hint in hints)
                index = next(h['index'] for h in hints if h['title'] == ENDING_TITLE)
                known = [{'kind': 'song', 'title': 'ときめきアン・ドゥ・トロワ♪', 'artist': 'Magic Vision Girls Party',
                          'libraryIndex': index, 'season': 1, 'role': 'ending', 'credit': 'ED'}]
            elif question == QUICK_THEME_CLUE:
                known = [{'kind': 'song', 'title': 'リスポーン!!', 'aliases': ['01. リスポーン!!'], 'artist': '前田佳織里',
                          'season': 1, 'role': 'op', 'credit': 'OP'}]
            else:
                known = []
            text = json.dumps({'candidates': known})
            self.reply({'output': [{'type': 'message', 'content': [{'type': 'output_text', 'text': text}]}]})
            return
        if self.path != '/v1/responses' or self.headers.get('Authorization') != 'Bearer ' + MOCK_KEY or content.get('model') != 'mock-web-model' or content.get('tools') != [{'type': 'web_search'}] or content.get('tool_choice') != 'required' or content.get('stream') is not True:
            self.reply({'error': 'Unexpected web search request'}, 400)
            return
        raw = content['input']
        if isinstance(raw, list):
            user, call, result = raw
            clue = user['content']
            assert call['type'] == 'function_call' and call['name'] == 'search_library'
            assert result['type'] == 'function_call_output' and call['call_id'] == result['call_id']
            assert result['call_id'] == ('native' if clue == TOOL_MUSIC else 'relay')
            rows = json.loads(result['output'])['matches']
            assert len(rows) <= 24 and all(set(row) == {'index', 'kind', 'title', 'originalTitle', 'year', 'artists', 'album'} for row in rows)
            self.tool_rows.append((clue, rows))
            payload = {'question': clue}
        else:
            payload = json.loads(raw) if raw.startswith('{') else {'question': raw}
            clue = payload['question']
        self.received_clues.append(clue)
        self.first_request_at.setdefault(clue, time.monotonic())
        if clue in ('simulate unavailable AI', FALLBACK_CLUES[2]):
            self.reply({'error': 'Fixture unavailable'}, 503)
            return
        if clue == TOOL_SERIES:
            candidates = [{'libraryIndex': 0, 'sourceUrl': 'https://example.org/verified-show'}] if rows else []
        elif clue == FALLBACK_CLUES[0]:
            candidates = [{'kind': 'song', 'title': 'Opening only', 'artist': 'Test', 'role': 'op', 'credit': 'OP',
                           'sourceUrl': 'https://example.org/opening'}]
        elif clue == FALLBACK_CLUES[1]:
            candidates = [{'kind': 'song', 'title': 'Missing song', 'artist': 'Test', 'role': 'ed', 'credit': 'ED',
                           'season': 1, 'sourceUrl': 'https://example.org/ending'}]
        elif clue == SYMBOL_CLUE:
            # Without an index, two identical titles must be resolved by title and performer.
            candidates = [{'kind': 'song', 'title': '$・¥・€', 'artist': 'Fixture Artist', 'season': 1,
                           'role': 'ed', 'credit': 'ED', 'sourceUrl': 'https://example.org/qz'}]
        elif clue == TOOL_MUSIC:
            versions = [row for row in rows if row['title'] == ENDING_TITLE]
            assert any('Cover singer' in row['artists'] for row in versions), versions
            originals = [row for row in versions if any(artist.split(' · ')[0] == 'Magic Vision Girls Party' for artist in row['artists'])]
            assert len(originals) == 1 and originals[0]['album'] == ALBUM_TITLE, versions
            index = originals[0]['index']
            candidates = [{'kind': 'song', 'title': 'ときめきアン・ドゥ・トロワ♪', 'artist': 'Magic Vision Girls Party',
                           'libraryIndex': index, 'season': 1, 'role': 'ed', 'credit': 'ED', 'sourceUrl': 'https://example.org/ending'}]
        elif clue == 'smoke trace filter candidate':
            candidates = [{'kind': 'movie', 'title': ''}]
        elif clue == 'smoke trace unmatched candidate':
            candidates = [{'kind': 'movie', 'title': 'Absent diagnostic fixture', 'year': 2015}]
        elif clue == PREMIERE_CLUE:
            candidates = [{'kind': 'series', 'title': 'Foreign Release Name', 'aliases': ['A', 'B', 'C', 'D', 'E', PREMIERE_TITLE], 'year': 2023}]
        elif clue == IDENTITY_CLUE:
            candidates = [{'kind': 'series', 'title': 'Foreign Release Name', 'year': 2023,
                           'identityUrls': ['https://www.themoviedb.org/tv/987654']}]
        elif clue == SONG_CLUE:
            candidates = [{'kind': 'song', 'title': 'Foreign Song Title', 'aliases': [SONG_TITLE], 'artist': 'Hoshino Test',
                           'artistAliases': ['星野テスト'], 'album': 'Anime soundtrack', 'season': 'Season 1', 'role': 'op',
                           'credit': 'OP', 'sourceUrl': 'https://example.org/opening'}]
        elif clue.rstrip('?？') in ('亂世千金ED', '亂世千金OP'):
            hints = payload.get('libraryCandidates', [])
            assert all(set(hint) == {'index', 'title', 'artists', 'album'} and hint['album'] == ALBUM_TITLE for hint in hints), hints
            assert not any('Cover singer' in hint['artists'] for hint in hints), hints
            ending = {'kind': 'song', 'title': 'ときめきアン・ドゥ・トロワ♪', 'artist': '魔法映像ひろめ隊',
                      'season': 1, 'role': 'ed', 'credit': 'ED', 'sourceUrl': 'https://example.org/ending'}
            if {hint['title'] for hint in hints} == {ENDING_TITLE, '01. リスポーン!!'}:
                ending.update(aliases=[ENDING_TITLE], artistAliases=['Magic Vision Girls Party'])
            opening = {'kind': 'song', 'title': 'リスポーン!!', 'artist': '前田佳織里',
                       'season': 1, 'role': 'op', 'credit': 'OP', 'sourceUrl': 'https://example.org/opening'}
            candidates = [ending, opening]
            if clue.rstrip('?？').endswith('ED'):
                candidates.append({**opening, 'role': 'ed'})
        else:
            candidates = [{'kind': 'movie', 'title': FIXTURE_TITLE, 'year': 2015}]
        answer = {'candidates': candidates}
        if clue == SYMBOL_CLUE:
            answer['seriesNames'] = ['QZ星際航行']
        result = json.dumps(answer)
        message = {'type': 'message', 'content': [{'type': 'output_text', 'text': result}]}
        events = [
            {'type': 'response.web_search_call.completed', 'item_id': 'ws-fixture'},
            *({'type': 'response.output_text.delta', 'delta': result[p:p + 7]} for p in range(0, len(result), 7)),
            {'type': 'response.output_item.done', 'item': message},
            {'type': 'response.completed', 'response': {'output': [message]}},
        ]
        stream = ''.join('data: ' + json.dumps(event) + '\n\n' for event in events).encode('utf-8')
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream')
        self.send_header('Content-Length', str(len(stream)))
        self.end_headers()
        if clue == TOOL_SERIES and rows and not self.started_stream.is_set():
            split = stream.index(b'data: {"type": "response.output_item.done"')
            self.wfile.write(stream[:split])
            self.wfile.flush()
            self.started_stream.set()
            self.finish_stream.wait(4)
            stream = stream[split:]
        self.wfile.write(stream)


def wait_for_server():
    for _ in range(45):
        try:
            request('/Startup/User', headers=AUTH)
            return
        except (RuntimeError, URLError):
            time.sleep(2)
    raise RuntimeError('Disposable Jellyfin server never became available.')


def main():
    with ThreadingHTTPServer(('127.0.0.1', 0), FakeSearch) as fake:
        threading.Thread(target=fake.serve_forever, daemon=True).start()
        wait_for_server()
        request('/Startup/User', {'name': 'SmokeAdmin', 'password': 'Generated-for-CI-only!'}, AUTH)
        request('/Startup/Complete', {}, AUTH)
        auth = request('/Users/AuthenticateByName', {'Username': 'SmokeAdmin', 'Pw': 'Generated-for-CI-only!'}, AUTH)
        token = field(auth, 'AccessToken')
        user_id = field(field(auth, 'User'), 'Id')
        headers = {'Authorization': AUTH['Authorization'] + ', Token="' + token + '"'}
        original = request('/MediaClue/Settings', headers=headers)
        assert field(original, 'Enabled') is False and field(original, 'TimeoutSeconds') == 0
        assert field(original, 'ReasoningEffort') == '' and field(original, 'SearchContextSize') == ''
        config = {'apiUrl': f'http://127.0.0.1:{fake.server_port}/v1', 'apiKey': MOCK_KEY, 'model': 'mock-web-model', 'enabled': False,
                  'autoDetect': True, 'timeoutSeconds': 8}
        request('/MediaClue/Settings', config, headers)
        saved = request('/MediaClue/Settings', headers=headers)
        assert field(saved, 'HasKey') is True and field(saved, 'ApiKey') is None
        config['apiKey'] = ''
        assert field(request('/MediaClue/Models', config, headers), 'Models') == ['mock-web-model']
        assert field(request('/MediaClue/Test', config, headers), 'Title') == FIXTURE_TITLE
        params = urlencode({'name': 'CI Films', 'collectionType': 'movies', 'paths': '/media', 'refreshLibrary': 'false'})
        request('/Library/VirtualFolders?' + params, {'libraryOptions': {'enableInternetProviders': False}}, headers)
        music = urlencode({'name': 'CI Music', 'collectionType': 'music', 'paths': '/music', 'refreshLibrary': 'false'})
        request('/Library/VirtualFolders?' + music, {'libraryOptions': {'enableInternetProviders': False}}, headers)
        tv = urlencode({'name': 'CI TV', 'collectionType': 'tvshows', 'paths': '/tv', 'refreshLibrary': 'false'})
        request('/Library/VirtualFolders?' + tv, {'libraryOptions': {'enableInternetProviders': False}}, headers)
        request('/Library/Refresh', {}, headers)
        base = {'userId': user_id, 'includeItemTypes': 'Movie', 'recursive': 'true', 'limit': 10, 'fields': 'ProviderIds'}
        series = {**base, 'includeItemTypes': 'Series'}
        for attempt in range(45):
            if attempt == 20:
                request('/Library/Refresh', {}, headers)
            ordinary = request('/Items?' + urlencode({**base, 'searchTerm': FIXTURE_TITLE.rstrip('?')}), headers=headers)
            items = field(ordinary, 'Items') or []
            known = next((item for item in items if field(item, 'Name') == FIXTURE_TITLE), None)
            songs = {**base, 'includeItemTypes': 'Audio', 'fields': 'Path'}
            tracks = request('/Items?' + urlencode({**songs, 'searchTerm': SONG_TITLE}), headers=headers)
            paths = {field(track, 'Path'): field(track, 'Id') for track in field(tracks, 'Items') or []}
            all_tracks = request('/Items?' + urlencode({**songs, 'limit': 60}), headers=headers)
            theme_paths = {field(track, 'Path'): field(track, 'Id') for track in field(all_tracks, 'Items') or []}
            premieres = request('/Items?' + urlencode({**series, 'searchTerm': PREMIERE_TITLE}), headers=headers)
            premiere = next((item for item in field(premieres, 'Items') or [] if field(item, 'Name') == PREMIERE_TITLE), None)
            if (known is not None and premiere is not None and {'/music/original.mp3', '/music/cover.mp3'} <= paths.keys()
                    and SYMBOL_PATHS | {OPENING_PATH, ENDING_PATH, COVER_PATH} <= theme_paths.keys()):
                break
            time.sleep(2)
        else:
            visible = request('/Items?' + urlencode(base), headers=headers)
            titles = [field(item, 'Name') for item in field(visible, 'Items') or []]
            raise RuntimeError(f'The fixtures did not appear in normal library search. Movies: {titles}; music: {list(paths)}; themes: {list(theme_paths)}; premiere: {premiere}')
        assert field(known, 'ProviderIds').get('Tmdb') == '987654', known
        assert field(premiere, 'ProviderIds').get('Tmdb') == '987654', premiere
        assert field(premiere, 'ProductionYear') == 2024, premiere
        assert str(field(premiere, 'PremiereDate')).startswith('2025-01-07'), premiere
        config['enabled'] = True
        request('/MediaClue/Settings', config, headers)
        calls = (len(FakeSearch.received_recalls), len(FakeSearch.received_clues))
        direct = request('/Items?' + urlencode({**base, 'searchTerm': FIXTURE_TITLE}), headers=headers)
        assert any(field(item, 'Id') == field(known, 'Id') for item in field(direct, 'Items')), direct
        assert calls == (len(FakeSearch.received_recalls), len(FakeSearch.received_clues)), 'A native match was sent to AI.'
        partial = '吃果'
        with ThreadPoolExecutor() as workers:
            superseded = workers.submit(request, '/Items?' + urlencode({**series, 'searchTerm': partial}), headers=headers)
            time.sleep(0.8)
            entered_at = time.monotonic()
            short_search = request('/Items?' + urlencode({**series, 'searchTerm': PREMIERE_CLUE}), headers=headers)
            assert {field(item, 'Id') for item in field(short_search, 'Items')} == {field(premiere, 'Id')}, short_search
            assert not field(superseded.result(), 'Items')
        assert partial not in FakeSearch.first_request_at, FakeSearch.first_request_at
        assert FakeSearch.received_clues.count(PREMIERE_CLUE) == 1, FakeSearch.received_clues
        assert FakeSearch.first_request_at[PREMIERE_CLUE] - entered_at >= 4.8, 'AI was called before input settled.'
        enriched = request('/Items?' + urlencode({**base, 'searchTerm': 'astronaut stranded on Mars growing potatoes'}), headers=headers)
        assert any(field(item, 'Id') == field(known, 'Id') for item in field(enriched, 'Items')), enriched
        recalled = request('/Items?' + urlencode({**base, 'searchTerm': RECALL_CLUE}), headers=headers)
        assert any(field(item, 'Id') == field(known, 'Id') for item in field(recalled, 'Items')), recalled
        assert RECALL_CLUE in FakeSearch.received_recalls and RECALL_CLUE not in FakeSearch.received_clues, 'A known title still used web search.'
        calls = len(FakeSearch.received_clues) + len(FakeSearch.received_recalls)
        prefixed = request('/Items?' + urlencode({**base, 'searchTerm': 'Astronaut stranded on Mars growing potatoes?'}), headers=headers)
        assert any(field(item, 'Id') == field(known, 'Id') for item in field(prefixed, 'Items')), prefixed
        assert len(FakeSearch.received_clues) + len(FakeSearch.received_recalls) == calls, 'Matching case and punctuation variants did not reuse the same outcome.'
        song_result = request('/Items?' + urlencode({**songs, 'searchTerm': SONG_CLUE}), headers=headers)
        assert {field(item, 'Id') for item in field(song_result, 'Items')} == {paths['/music/original.mp3']}, song_result
        again = request('/Items?' + urlencode({**songs, 'searchTerm': SONG_CLUE + '?'}), headers=headers)
        assert {field(item, 'Id') for item in field(again, 'Items')} == {paths['/music/original.mp3']}, again
        assert FakeSearch.received_clues.count(SONG_CLUE) == 1 and SONG_CLUE + '?' not in FakeSearch.received_clues, FakeSearch.received_clues
        views = request('/UserViews?' + urlencode({'userId': user_id}), headers=headers)
        view_ids = {field(item, 'Name'): field(item, 'Id') for item in field(views, 'Items')}

        def find_items(filters, term):
            result = request('/Items?' + urlencode({**base, **filters, 'searchTerm': term}), headers=headers)
            return {field(item, 'Id') for item in field(result, 'Items')}

        assert find_items({'includeItemTypes': 'Movie,Series'}, IDENTITY_CLUE) == {field(premiere, 'Id')}
        assert not find_items({'includeItemTypes': 'Movie,Series', 'parentId': view_ids['CI Films']}, IDENTITY_CLUE)
        assert FakeSearch.received_clues.count(IDENTITY_CLUE) == 1, FakeSearch.received_clues
        before = len(FakeSearch.received_clues)
        assert not find_items({'includeItemTypes': 'Series,Episode', 'parentId': view_ids['CI Films']}, '亂世千金ED?')
        assert len(FakeSearch.received_clues) == before, FakeSearch.received_clues
        broad = {'includeItemTypes': 'Movie,Series,Episode,Playlist,MusicAlbum,Audio'}
        music_only = {'includeItemTypes': 'Audio', 'parentId': view_ids['CI Music']}
        with ThreadPoolExecutor() as workers:
            global_search = workers.submit(find_items, broad, '亂世千金ED?')
            music_search = workers.submit(find_items, music_only, '亂世千金ED?')
            expected = {theme_paths[ENDING_PATH]}
            global_items, music_items = global_search.result(), music_search.result()
            assert global_items == music_items == expected, (global_items, music_items, expected)
        assert len(FakeSearch.received_clues) == before + 1, FakeSearch.received_clues
        assert find_items(broad, '亂世千金OP?') == {theme_paths[OPENING_PATH]}
        assert len(FakeSearch.received_clues) == before + 2, FakeSearch.received_clues
        quick = find_items(broad, QUICK_THEME_CLUE)
        assert quick == {theme_paths[OPENING_PATH]}, quick
        for _ in range(20):
            if QUICK_THEME_CLUE in FakeSearch.received_clues:
                break
            time.sleep(0.5)
        else:
            raise AssertionError('A quick theme answer did not start the full web verification.')
        try:
            request('/MediaClue/Models', {**config, 'apiUrl': 'invalid'}, headers)
        except RuntimeError as exc:
            assert '"errorEn"' in str(exc) and '"errorHans"' in str(exc) and 'Enter an HTTP or HTTPS' in str(exc), exc
        else:
            raise AssertionError('Invalid settings did not return localized errors.')
        for phrase in ['simulate unavailable AI', 'Simulate unavailable AI?']:
            request('/Items?' + urlencode({**base, 'searchTerm': phrase}), headers=headers)
        assert FakeSearch.received_clues.count('simulate unavailable AI') == 1 and 'Simulate unavailable AI?' not in FakeSearch.received_clues
        for clue in ['smoke trace filter candidate', 'smoke trace unmatched candidate']:
            result = request('/Items?' + urlencode({**base, 'searchTerm': clue}), headers=headers)
            assert not field(result, 'Items'), result
            assert FakeSearch.received_clues.count(clue) == 1, FakeSearch.received_clues
        recent = request('/MediaClue/Recent', headers=headers)
        routes = {(field(row, 'Clue'), field(row, 'Route')) for row in recent}
        assert {(RECALL_CLUE, 'knowledge'), (PREMIERE_CLUE, 'web'), (QUICK_THEME_CLUE, 'quick')} <= routes, routes
        assert any(field(row, 'Route') == 'error' for row in recent), routes
        recalls_before = sum(1 for raw in FakeSearch.received_recalls if RECALL_CLUE in raw)
        forgotten = request('/MediaClue/Forget', {'Clue': RECALL_CLUE}, headers=headers)
        assert field(forgotten, 'removed') >= 1, forgotten
        asked_again = request('/Items?' + urlencode({**base, 'searchTerm': RECALL_CLUE}), headers=headers)
        assert any(field(item, 'Id') == field(known, 'Id') for item in field(asked_again, 'Items')), asked_again
        assert sum(1 for raw in FakeSearch.received_recalls if RECALL_CLUE in raw) == recalls_before + 1, 'A cleared clue did not ask AI again.'
        request('/MediaClue/ClearCache', {}, headers=headers)
        try:
            request('/MediaClue/Forget', {'Clue': ' '}, headers=headers)
            raise AssertionError('An empty clue was accepted.')
        except RuntimeError as error:
            assert 'HTTP 400' in str(error), error
        assert not field(original, 'UseLibraryTool') and not FakeSearch.tool_questions
        config['useLibraryTool'] = True
        request('/MediaClue/Settings', config, headers)
        assert field(request('/MediaClue/Settings', headers=headers), 'UseLibraryTool') is True
        assert find_items(base, FIXTURE_TITLE) == {field(known, 'Id')} and not FakeSearch.tool_questions
        with ThreadPoolExecutor() as workers:
            movie_result = workers.submit(find_items, base, TOOL_SERIES)
            series_result = workers.submit(find_items, series, TOOL_SERIES)
            audio_result = workers.submit(find_items, songs, TOOL_SERIES)
            combined_result = workers.submit(find_items, broad, TOOL_SERIES)
            assert FakeSearch.started_stream.wait(12), 'Expected streamed library selection'
            try:
                pending = [r for r in request('/MediaClue/Recent', headers=headers) if field(r, 'Clue') == TOOL_SERIES]
                assert len(pending) == 1 and field(pending[0], 'State') == 'running', pending
                assert field(pending[0], 'Matches') is None, pending
            finally:
                FakeSearch.finish_stream.set()
            assert not movie_result.result() and not audio_result.result()
            assert series_result.result() == combined_result.result() == {field(premiere, 'Id')}
        finished = [r for r in request('/MediaClue/Recent', headers=headers) if field(r, 'Clue') == TOOL_SERIES]
        assert len(finished) == 1 and field(finished[0], 'Matches') == 1 and not field(finished[0], 'Cached'), finished
        assert field(finished[0], 'ClientState') == 'returned' and field(finished[0], 'State') == 'done', finished
        assert find_items(broad, TOOL_SERIES + '?') == {field(premiere, 'Id')}
        cached = request('/MediaClue/Recent', headers=headers)[0]
        assert field(cached, 'Cached') and field(cached, 'Matches') == 1 and field(cached, 'Milliseconds') == 0, cached
        assert FakeSearch.tool_questions == [TOOL_SERIES], FakeSearch.tool_questions
        assert TOOL_SERIES not in FakeSearch.received_recalls, 'Unexpected knowledge request alongside the library tool.'
        assert FakeSearch.received_clues.count(TOOL_SERIES) == 1, FakeSearch.received_clues
        assert len(FakeSearch.tool_rows) == 1 and [row['title'] for row in FakeSearch.tool_rows[0][1]] == [PREMIERE_TITLE]
        restricted = {'includeItemTypes': 'Movie,Series', 'parentId': view_ids['CI Films']}
        assert not find_items(restricted, TOOL_SERIES)
        assert FakeSearch.tool_rows[-1] == (TOOL_SERIES, []), FakeSearch.tool_rows
        assert find_items(music_only, TOOL_MUSIC) == {theme_paths[ENDING_PATH]}
        assert FakeSearch.tool_questions.count(TOOL_MUSIC) == 1
        before_symbols = (len(FakeSearch.tool_questions), len(FakeSearch.received_recalls), len(FakeSearch.received_clues))
        exact = find_items(music_only, '$・¥・€')
        assert exact == {theme_paths[SYMBOL_DIR + name + '.mp3'] for name in ('currency', 'cover')}, exact
        punctuation = find_items(songs, '!?')
        assert punctuation == {theme_paths[SYMBOL_DIR + 'punctuation.mp3']}, punctuation
        assert before_symbols == (len(FakeSearch.tool_questions), len(FakeSearch.received_recalls), len(FakeSearch.received_clues))
        assert not find_items({'includeItemTypes': 'Audio', 'parentId': view_ids['CI Films']}, '＄・￥・€')
        assert FakeSearch.received_clues.count('＄・￥・€') == 1, 'A scoped literal miss must still use AI.'
        expected_song = {theme_paths[SYMBOL_DIR + 'currency.mp3']}
        matched = find_items(songs, SYMBOL_CLUE)
        assert matched == expected_song, (matched, expected_song, FakeSearch.tool_rows[-1])
        assert find_items(broad, SYMBOL_CLUE) == expected_song
        assert FakeSearch.tool_questions.count(SYMBOL_CLUE) == FakeSearch.received_clues.count(SYMBOL_CLUE) == 1
        assert any(h['title'] == '＄・￥・€' for raw in FakeSearch.received_recalls if raw.startswith('{')
                   and json.loads(raw).get('question') == SYMBOL_CLUE for h in json.loads(raw).get('libraryCandidates', []))
        assert not find_items({'includeItemTypes': 'Audio', 'parentId': view_ids['CI Films']}, SYMBOL_CLUE)
        print('Verified literal punctuation, short series hints, cover rejection, cached matches and library scope.', flush=True)
        # The Android client can request another category after verification finishes. Neither an empty
        # list, a nonmatching list, nor an upstream error should hide the scoped quick result or retry AI.
        for clue in FALLBACK_CLUES:
            assert find_items(broad, clue) == {theme_paths[ENDING_PATH]}, clue
            for _ in range(20):
                if clue in FakeSearch.received_clues:
                    break
                time.sleep(0.1)
            time.sleep(0.5)
            assert find_items({'includeItemTypes': 'Audio', 'mediaTypes': 'Audio'}, clue) == {theme_paths[ENDING_PATH]}, clue
            assert FakeSearch.received_clues.count(clue) == FakeSearch.tool_questions.count(clue) == 1, clue
            assert sum(clue in raw for raw in FakeSearch.received_recalls) == 1, clue
        assert not find_items({'includeItemTypes': 'Audio', 'parentId': view_ids['CI Films']}, FALLBACK_CLUES[0])
        assert find_items(base, TOOL_UNSUPPORTED) == {field(known, 'Id')}
        assert FakeSearch.tool_questions.count(TOOL_UNSUPPORTED) == FakeSearch.received_clues.count(TOOL_UNSUPPORTED) == 1
        print('Verified library tool replay, scope isolation, category sharing, songs and unsupported-provider fallback.', flush=True)
        fake.shutdown()


if __name__ == '__main__':
    main()
