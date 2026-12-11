import json
import os
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import Request, urlopen


SERVER = os.environ.get('MEDIA_CLUE_TEST_SERVER', 'http://127.0.0.1:8096')
FIXTURE_TITLE = 'Media Clue Orbit Fixture'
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
        result = json.dumps({'candidates': [{'kind': 'movie', 'title': FIXTURE_TITLE, 'year': 2015}]})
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
        assert field(original, 'Enabled') is False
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
        request('/Library/Refresh', {}, headers)
        base = {'userId': user_id, 'includeItemTypes': 'Movie', 'recursive': 'true', 'limit': 10}
        for attempt in range(45):
            if attempt == 20:
                request('/Library/Refresh', {}, headers)
            ordinary = request('/Items?' + urlencode({**base, 'searchTerm': FIXTURE_TITLE}), headers=headers)
            items = field(ordinary, 'Items') or []
            known = next((item for item in items if field(item, 'Name') == FIXTURE_TITLE), None)
            if known is not None:
                break
            time.sleep(2)
        else:
            visible = request('/Items?' + urlencode(base), headers=headers)
            titles = [field(item, 'Name') for item in field(visible, 'Items') or []]
            raise RuntimeError(f'The fixture did not appear in the normal library search. Visible titles: {titles}')
        enriched = request('/Items?' + urlencode({**base, 'searchTerm': 'AI astronaut stranded on Mars growing potatoes'}), headers=headers)
        assert any(field(item, 'Id') == field(known, 'Id') for item in field(enriched, 'Items')), enriched
        print('Loaded plugin, saved server-side credentials, listed models, tested web tools, and returned the real library item through native search.', flush=True)
        fake.shutdown()


if __name__ == '__main__':
    main()
