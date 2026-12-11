import json
import os
import re
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import Request, urlopen

from websocket import WebSocketTimeoutException, create_connection


SERVER = os.environ.get('MEDIA_CLUE_TEST_SERVER', 'http://127.0.0.1:8096')
FIXTURE_TITLE = 'Media Clue Orbit Fixture?'
SONG_TITLE = 'Media Clue Signal Fixture'
SONG_CLUE = '星際信號的片頭曲'
MOCK_KEY = 'media-clue-fictional-test-key'
AUTH = {'Authorization': 'MediaBrowser Client="Media Clue CI", Device="Hosted test", DeviceId="media-clue-ci", Version="0.1"'}


def field(obj, name):
    return obj.get(name, obj.get(name[0].lower() + name[1:]))


def request(path, data=None, headers=None):
    payload = json.dumps(data).encode('utf-8') if data is not None else None
    req = Request(SERVER + path, data=payload, headers={**(headers or {}), 'Content-Type': 'application/json'})
    try:
        with urlopen(req, timeout=20) as response:
            content = response.read()
            return json.loads(content) if content else None
    except HTTPError as error:
        raise RuntimeError(f'{path.split("?")[0]} returned HTTP {error.code}: {error.read(1500).decode(errors="replace")}') from error


class FakeSearch(BaseHTTPRequestHandler):
    received_clues = []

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
        if self.path != '/v1/responses' or self.headers.get('Authorization') != 'Bearer ' + MOCK_KEY or content.get('model') != 'mock-web-model' or content.get('tools') != [{'type': 'web_search'}] or content.get('tool_choice') != 'required' or content.get('stream') is not True:
            self.reply({'error': 'Unexpected web search request'}, 400)
            return
        self.received_clues.append(content.get('input'))
        if content.get('input') == 'simulate unavailable AI':
            self.reply({'error': 'Fixture unavailable'}, 503)
            return
        if content.get('input') == SONG_CLUE:
            candidate = {'kind': 'song', 'title': SONG_TITLE, 'artist': 'Hoshino Test',
                         'artistAliases': ['星野テスト'], 'album': 'Anime soundtrack', 'season': 'Season 1', 'episodes': 3, 'role': 'op',
                         'credit': 'OP', 'sourceUrl': 'https://example.org/opening'}
        else:
            candidate = {'kind': 'movie', 'title': FIXTURE_TITLE, 'year': 2015}
        result = json.dumps({'candidates': [candidate]})
        message = {'type': 'message', 'content': [{'type': 'output_text', 'text': result}]}
        events = [
            {'type': 'response.web_search_call.completed', 'item_id': 'ws-fixture'},
            {'type': 'response.output_item.done', 'item': message},
            {'type': 'response.completed', 'response': {'output': [message]}},
        ]
        stream = ''.join('data: ' + json.dumps(event) + '\n\n' for event in events).encode('utf-8')
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream')
        self.send_header('Content-Length', str(len(stream)))
        self.end_headers()
        self.wfile.write(stream)


def wait_for_server():
    for _ in range(45):
        try:
            request('/Startup/User', headers=AUTH)
            return
        except (RuntimeError, URLError):
            time.sleep(2)
    raise RuntimeError('Disposable Jellyfin server never became available.')


def receive_popup(socket, timeout):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        socket.settimeout(max(0.05, deadline - time.monotonic()))
        try:
            frame = socket.recv()
        except WebSocketTimeoutException:
            return None
        if not frame:
            return None
        event = json.loads(frame)
        data = field(event, 'Data') or {}
        if field(event, 'MessageType') == 'GeneralCommand' and field(data, 'Name') == 'DisplayMessage':
            return field(data, 'Arguments') or {}
    return None


def verify_popup_preferences(admin_headers):
    password = 'Viewer-fixture-used-only-in-CI!'
    request('/Users/New', {'Name': 'SmokeViewer', 'Password': password}, admin_headers)
    device_id = 'media-clue-viewer'
    viewer_auth = {'Authorization': AUTH['Authorization'].replace('media-clue-ci', device_id)}
    auth = request('/Users/AuthenticateByName', {'Username': 'SmokeViewer', 'Pw': password}, viewer_auth)
    viewer = field(auth, 'User')
    assert field(field(viewer, 'Policy'), 'IsAdministrator') is False
    uid, token = field(viewer, 'Id'), field(auth, 'AccessToken')
    viewer_headers = {'Authorization': viewer_auth['Authorization'] + ', Token="' + token + '"'}
    request('/Sessions/Capabilities/Full', {'supportedCommands': ['DisplayMessage'], 'supportsMediaControl': True}, viewer_headers)
    address = SERVER.replace('http', 'ws', 1) + '/socket?' + urlencode({'api_key': token, 'deviceId': device_id})
    socket = create_connection(address, timeout=5, suppress_origin=True)

    def search(term):
        return request('/Items?' + urlencode({'userId': uid, 'searchTerm': term, 'includeItemTypes': 'Audio', 'recursive': 'true', 'limit': 10}), headers=viewer_headers)

    def preference(headers):
        saved = request('/DisplayPreferences/f5d0e88c-167d-4ce5-bbc9-d37be3ad22af?client=MediaClue', headers=headers)
        return (field(saved, 'CustomPrefs') or {}).get('showSearchPopups') == 'true'

    def settings_code(expected):
        search('Media Clue settings')
        notice = receive_popup(socket, 3)
        assert notice is not None, 'The authenticated viewer did not receive a settings control.'
        text = field(notice, 'Text') or ''
        assert 'Popups are ' + expected in text, text
        code = re.search(r'Media Clue popup ([0-9]{6})', text)
        assert code is not None, text
        return 'Media Clue popup ' + code.group(1)

    try:
        assert not preference(viewer_headers)
        songs = search(SONG_CLUE)
        assert field(songs, 'Items'), 'Default-off viewers still receive matching library songs.'
        assert receive_popup(socket, 0.5) is None, 'Default-off viewers received a result popup.'
        calls = len(FakeSearch.received_clues)
        opt_in = settings_code('off')
        search(opt_in)
        assert preference(viewer_headers) and not preference(admin_headers)
        assert receive_popup(socket, 3) is not None, 'The explicit settings change did not confirm.'
        search(SONG_CLUE)
        popup = receive_popup(socket, 3)
        assert popup is not None and SONG_TITLE in (field(popup, 'Text') or '')
        opt_out = settings_code('on')
        search(opt_out)
        assert not preference(viewer_headers)
        assert receive_popup(socket, 3) is not None
        search(opt_in)
        assert not preference(viewer_headers), 'Replaying an old code re-enabled popups.'
        assert receive_popup(socket, 0.5) is None
        assert len(FakeSearch.received_clues) == calls, 'Popup settings or reread sent a fresh AI request.'
    finally:
        socket.close()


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
        config = {'apiUrl': f'http://127.0.0.1:{fake.server_port}/v1', 'apiKey': MOCK_KEY, 'model': 'mock-web-model', 'enabled': True,
                  'autoDetect': True, 'showDeviceMessages': False, 'timeoutSeconds': 8}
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
        request('/Library/Refresh', {}, headers)
        base = {'userId': user_id, 'includeItemTypes': 'Movie', 'recursive': 'true', 'limit': 10}
        for attempt in range(45):
            if attempt == 20:
                request('/Library/Refresh', {}, headers)
            ordinary = request('/Items?' + urlencode({**base, 'searchTerm': FIXTURE_TITLE.rstrip('?')}), headers=headers)
            items = field(ordinary, 'Items') or []
            known = next((item for item in items if field(item, 'Name') == FIXTURE_TITLE), None)
            songs = {**base, 'includeItemTypes': 'Audio', 'fields': 'Path'}
            tracks = request('/Items?' + urlencode({**songs, 'searchTerm': SONG_TITLE}), headers=headers)
            paths = {field(track, 'Path'): field(track, 'Id') for track in field(tracks, 'Items') or []}
            if known is not None and '/music/original.mp3' in paths and '/music/cover.mp3' in paths:
                break
            time.sleep(2)
        else:
            visible = request('/Items?' + urlencode(base), headers=headers)
            titles = [field(item, 'Name') for item in field(visible, 'Items') or []]
            raise RuntimeError(f'The fixtures did not appear in normal library search. Movies: {titles}; music: {list(paths)}')
        direct = request('/Items?' + urlencode({**base, 'searchTerm': FIXTURE_TITLE}), headers=headers)
        assert any(field(item, 'Id') == field(known, 'Id') for item in field(direct, 'Items')), direct
        assert FIXTURE_TITLE not in FakeSearch.received_clues, 'An exact library title was sent to AI.'
        enriched = request('/Items?' + urlencode({**base, 'searchTerm': 'AI astronaut stranded on Mars growing potatoes'}), headers=headers)
        assert any(field(item, 'Id') == field(known, 'Id') for item in field(enriched, 'Items')), enriched
        song_result = request('/Items?' + urlencode({**songs, 'searchTerm': SONG_CLUE}), headers=headers)
        assert {field(item, 'Id') for item in field(song_result, 'Items')} == {paths['/music/original.mp3']}, song_result
        again = request('/Items?' + urlencode({**songs, 'searchTerm': 'AI ' + SONG_CLUE + '?'}), headers=headers)
        assert {field(item, 'Id') for item in field(again, 'Items')} == {paths['/music/original.mp3']}, again
        assert FakeSearch.received_clues.count(SONG_CLUE) == 1 and SONG_CLUE + '?' not in FakeSearch.received_clues, FakeSearch.received_clues
        try:
            request('/MediaClue/Models', {**config, 'apiUrl': 'invalid'}, headers)
        except RuntimeError as exc:
            assert '"errorEn"' in str(exc) and '"errorHans"' in str(exc) and 'Enter an HTTP or HTTPS' in str(exc), exc
        else:
            raise AssertionError('Invalid settings did not return localized errors.')
        for phrase in ['AI simulate unavailable AI', 'AI Simulate unavailable AI?']:
            request('/Items?' + urlencode({**base, 'searchTerm': phrase}), headers=headers)
        assert FakeSearch.received_clues.count('simulate unavailable AI') == 1 and 'Simulate unavailable AI?' not in FakeSearch.received_clues
        config['showDeviceMessages'] = True
        request('/MediaClue/Settings', config, headers)
        verify_popup_preferences(headers)
        print('Verified default-off popups, per-account opt-in, and replay protection through native search.', flush=True)
        print('Verified the packaged plugin, native search results, and one upstream call per clue including failures.', flush=True)
        fake.shutdown()


if __name__ == '__main__':
    main()
