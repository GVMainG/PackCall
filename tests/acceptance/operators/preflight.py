"""Validate merged Compose before up. Pass exactly the same -p/-f/--env-file options."""
import json
import math
import re
import subprocess
import sys
from urllib.parse import urlsplit

HOSTS = ['packcall.api', 'packcall.worker', 'packcall.migrator']
API, WORKER, MIGRATOR = HOSTS
DB = 'packcall.db'
UI = 'packcall.ui'
HTTP_EMULATOR = 'packcall.test-email-operator'
TELEGRAM_EMULATOR = 'packcall.test-telegram'
EMAIL_LOCAL = 'Operators__email__EmailMockAgnostic__'
EMAIL_HTTP = 'Operators__email__EmailMockAgnosticHttp__'
TELEGRAM = 'Operators__telegram__telegram-bot__'
TELEGRAM_LIVE = 'Operators__telegram__telegram-bot-live__'
LEGACY_OPERATOR_PREFIXES = (
    'Operators__EmailMockAgnostic__',
    'Operators__EmailMockAgnosticHttp__',
    'Operators__telegram-bot__',
)
BOOL_PARAMETERS = ('Enabled', 'SimulateErrors')
NUMBER = re.compile(r'[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?')


def _environment(services, host):
    values = services[host].get('environment') or {}
    if not isinstance(values, dict):
        raise ValueError(f'{host}: environment must be a mapping')
    return {key: '' if value is None else str(value) for key, value in values.items()}


def _bool(key, raw):
    value = str(raw).strip().lower()
    if value not in ('true', 'false'):
        raise ValueError(f'{key}: invalid configuration')
    return value == 'true'


def _url(key, raw):
    text = str(raw).strip()
    try:
        parsed = urlsplit(text)
        if (parsed.scheme not in ('http', 'https') or not parsed.hostname
                or parsed.username is not None or parsed.password is not None
                or parsed.path not in ('', '/') or '?' in text or '#' in text
                or any(c.isspace() for c in text)):
            raise ValueError()
        parsed.port
    except (ValueError, TypeError):
        raise ValueError(f'{key}: invalid configuration') from None
    return parsed, text


def _timeout(key, raw):
    text = str(raw).strip()
    if not NUMBER.fullmatch(text):
        raise ValueError(f'{key}: invalid configuration')
    seconds = float(text)
    if not math.isfinite(seconds) or not 0 < seconds <= 30:
        raise ValueError(f'{key}: invalid configuration')
    return seconds


def _operator_settings(values, prefix, source_host):
    """Return normalized open settings of one canonical operator and reject legacy keys."""
    settings = {}
    for key, raw in values.items():
        if not key.startswith(prefix):
            continue
        parameter = key[len(prefix):]
        if parameter in BOOL_PARAMETERS:
            settings[parameter] = _bool(key, raw)
        elif parameter == 'Url':
            settings[parameter] = _url(key, raw)[1]
        elif parameter == 'TimeoutSeconds':
            settings[parameter] = _timeout(key, raw)
        else:
            settings[parameter] = raw.strip()
    if 'Enabled' in settings:
        settings['Enabled'] = bool(settings['Enabled'])
    return settings


def _networks(service):
    attached = service.get('networks')
    if not attached:
        return {'default'}
    return set(attached.keys()) if isinstance(attached, dict) else set(attached)


def _validate_common(services):
    for host in HOSTS:
        values = _environment(services, host)
        for key in values:
            if key == 'TELEGRAM_SEND_MODE':
                raise ValueError('TELEGRAM_SEND_MODE: removed switch must not be passed to hosts')
            if host != WORKER and key.startswith('TELEGRAM_SMTP_'):
                raise ValueError(f'{key}: SMTP settings must reach only packcall.worker')
            if key.startswith('TEST_'):
                raise ValueError(f'{key}: legacy test settings must not be passed to hosts')
            if any(key.startswith(prefix) for prefix in LEGACY_OPERATOR_PREFIXES):
                raise ValueError(f'{key}: legacy operator settings must not be passed to hosts')
            if key.startswith('Operators__') and not key.startswith((EMAIL_LOCAL, EMAIL_HTTP, TELEGRAM, TELEGRAM_LIVE)):
                raise ValueError(f'{key}: unknown operator configuration path')
    environments = [str(_environment(services, host).get('PACKCALL_ENVIRONMENT', '')).strip().lower()
                    for host in HOSTS]
    if any(environment not in ('test', 'prod') for environment in environments):
        raise ValueError('PACKCALL_ENVIRONMENT: invalid merged configuration')
    if len(set(environments)) != 1:
        raise ValueError('Host configuration must agree on PACKCALL_ENVIRONMENT')
    return environments[0]


def validate(services, networks=None):
    environment = _validate_common(services)
    if environment == 'prod':
        validate_prod(services, networks)
    else:
        validate_test(services, networks)


def _validate_loopback_port(services, name, target):
    ports = services[name].get('ports') or []
    if not any(isinstance(port, dict) and port.get('host_ip') == '127.0.0.1' and port.get('target') == target
               for port in ports):
        raise ValueError(f'{name}: loopback publication of port {target} is required')


def validate_prod(services, networks=None):
    if set(services) != {API, WORKER, MIGRATOR, DB, UI}:
        raise ValueError('prod stand must contain exactly db, migrator, api, worker and ui')
    for host in HOSTS:
        values = _environment(services, host)
        if any(key.startswith('Operators__email__') for key in values):
            raise ValueError('Email operator settings are forbidden in prod')
        if host != WORKER and 'TELEGRAM_BOT_TOKEN' in values:
            raise ValueError('TELEGRAM_BOT_TOKEN must reach only packcall.worker')
        if 'TELEGRAM_TEST_BOT_TOKEN' in values:
            raise ValueError('TELEGRAM_TEST_BOT_TOKEN is forbidden in prod')
        if 'TELEGRAM_TEST_CHAT_ID' in values:
            raise ValueError('TELEGRAM_TEST_CHAT_ID: single-chat restriction is removed')
        base_url = values.get('TELEGRAM_API_BASE_URL')
        if base_url is not None and base_url.strip():
            if base_url.strip().rstrip('/').lower() != 'https://api.telegram.org':
                raise ValueError('TELEGRAM_API_BASE_URL: only the official Bot API is allowed in prod')
    for emulator in (HTTP_EMULATOR, TELEGRAM_EMULATOR):
        if emulator in services:
            raise ValueError(f'{emulator}: emulators are forbidden in prod')

    telegram = {}
    for host in (API, WORKER):
        values = _environment(services, host)
        telegram[host] = _operator_settings(values, TELEGRAM, host)
        raw_enabled = values.get(TELEGRAM + 'Enabled')
        enabled = _bool(TELEGRAM + 'Enabled', raw_enabled) if raw_enabled is not None else False
        telegram[host]['Enabled'] = enabled
    if telegram[API] != telegram[WORKER]:
        raise ValueError('Telegram operator settings must agree between Api and Worker')
    enabled = telegram[API].get('Enabled', False)
    if enabled:
        if not _environment(services, WORKER).get('TELEGRAM_BOT_TOKEN', '').strip():
            raise ValueError('TELEGRAM_BOT_TOKEN: missing worker configuration')
    _validate_loopback_port(services, API, 8080)
    _validate_loopback_port(services, UI, 80)
    for name, service in services.items():
        if _networks(service) != {'default'}:
            raise ValueError(f'{name}: prod services must use only the default network')
    if networks is not None:
        default = networks.get('default')
        if default is None or default.get('internal') is True:
            raise ValueError('default: prod network must not be internal')
        if set(networks) != {'default'}:
            raise ValueError('prod must declare only the default network')


def validate_test(services, networks=None):
    if set(services) != {API, WORKER, MIGRATOR, DB, HTTP_EMULATOR, TELEGRAM_EMULATOR, UI}:
        raise ValueError('test stand must contain exactly db, migrator, api, worker, both emulators and ui')
    settings = {}
    telegram_urls = []
    for host in (API, WORKER):
        values = _environment(services, host)
        if 'TELEGRAM_BOT_TOKEN' in values:
            raise ValueError('TELEGRAM_BOT_TOKEN is forbidden in test')
        if 'TELEGRAM_TEST_CHAT_ID' in values:
            raise ValueError('TELEGRAM_TEST_CHAT_ID is forbidden in test')
        local = _operator_settings(values, EMAIL_LOCAL, host)
        http = _operator_settings(values, EMAIL_HTTP, host)
        telegram = _operator_settings(values, TELEGRAM, host)
        live = _operator_settings(values, TELEGRAM_LIVE, host)
        if local.get('Enabled') is not True:
            raise ValueError('Operators:email:EmailMockAgnostic:Enabled must be true for both hosts in test')
        if 'SimulateErrors' not in local:
            raise ValueError('Operators:email:EmailMockAgnostic:SimulateErrors: missing configuration')
        if http.get('Enabled') is not True:
            raise ValueError('Operators:email:EmailMockAgnosticHttp:Enabled must be true for both hosts in test')
        if http.get('SimulateErrors') is None:
            raise ValueError(f'{EMAIL_HTTP}SimulateErrors: missing configuration')
        if 'Url' not in http:
            raise ValueError(f'{EMAIL_HTTP}Url: missing configuration')
        if 'TimeoutSeconds' not in http:
            raise ValueError(f'{EMAIL_HTTP}TimeoutSeconds: missing configuration')
        _url(EMAIL_HTTP + 'Url', http['Url'])
        if telegram.get('Enabled') is not True:
            raise ValueError('Operators:telegram:telegram-bot:Enabled must be true for both hosts in test')
        if 'Enabled' not in live:
            raise ValueError('Operators:telegram:telegram-bot-live:Enabled: missing configuration')
        settings[host] = {'local': local, 'http': http, 'telegram': telegram, 'live': live}
        base_url = values.get('TELEGRAM_API_BASE_URL')
        if base_url is None or not base_url.strip():
            raise ValueError('TELEGRAM_API_BASE_URL: missing configuration')
        parsed, _ = _url('TELEGRAM_API_BASE_URL', base_url)
        if (parsed.hostname or '').rstrip('.').lower() == 'api.telegram.org':
            raise ValueError('TELEGRAM_API_BASE_URL: real Bot API is forbidden in test')
        telegram_urls.append((host, parsed, base_url.strip()))
    if settings[API] != settings[WORKER]:
        raise ValueError('Host configuration must agree, including operator settings')
    live_enabled = settings[API]['live']['Enabled']
    if len({url for _, _, url in telegram_urls}) != 1:
        raise ValueError('TELEGRAM_API_BASE_URL must agree between Api and Worker')
    for host in HOSTS:
        values = _environment(services, host)
        if 'TELEGRAM_BOT_TOKEN' in values:
            raise ValueError('TELEGRAM_BOT_TOKEN is forbidden in test')
        if 'TELEGRAM_TEST_CHAT_ID' in values:
            raise ValueError('TELEGRAM_TEST_CHAT_ID is forbidden in test')
        if 'TELEGRAM_TEST_BOT_TOKEN' in values and (host != WORKER or not live_enabled):
            raise ValueError('TELEGRAM_TEST_BOT_TOKEN must reach only Worker with live Test explicitly enabled')
        if host == MIGRATOR:
            for key in values:
                if key == 'TELEGRAM_API_BASE_URL' or key.startswith('Operators__'):
                    raise ValueError('Operators settings must reach only Api and Worker')

    local = settings[API]['local']
    http = settings[API]['http']
    if local.get('SimulateErrors') != http.get('SimulateErrors'):
        raise ValueError('Email operators must share SimulateErrors')
    if live_enabled and not _environment(services, WORKER).get('TELEGRAM_TEST_BOT_TOKEN', '').strip():
        raise ValueError('TELEGRAM_TEST_BOT_TOKEN: missing worker configuration')
    for host, parsed, _ in telegram_urls:
        if (parsed.hostname or '').rstrip('.').lower() != TELEGRAM_EMULATOR or parsed.port != 8000:
            raise ValueError('TELEGRAM_API_BASE_URL must target the test Telegram emulator')
    for emulator in (HTTP_EMULATOR, TELEGRAM_EMULATOR):
        condition = ((services[WORKER].get('depends_on') or {}).get(emulator) or {}).get('condition')
        if condition != 'service_healthy':
            raise ValueError(f'{emulator}: Worker must wait for service_healthy')
    for name, service in services.items():
        attached = _networks(service)
        if name == API:
            if attached != {'default', 'edge'}:
                raise ValueError('packcall.api must be attached to default and edge only')
        elif name == UI:
            if attached != {'edge'}:
                raise ValueError('packcall.ui must be attached to the edge network only')
        elif name == WORKER and live_enabled:
            if attached != {'default', 'edge'}:
                raise ValueError('live Test Worker must be attached to default and edge')
        elif attached != {'default'}:
            raise ValueError(f'{name}: only the internal default network is allowed')
    if networks is not None:
        default = networks.get('default')
        edge = networks.get('edge')
        if default is None or default.get('internal') is not True:
            raise ValueError('default: test network must be internal')
        if edge is None or edge.get('internal', False) is not False:
            raise ValueError('edge: test edge network must be non-internal')
        if set(networks) != {'default', 'edge'}:
            raise ValueError('test must declare only default and edge networks')
    _validate_loopback_port(services, API, 8080)
    _validate_loopback_port(services, UI, 80)


def main():
    result = subprocess.run(['docker', 'compose', *sys.argv[1:], 'config', '--format', 'json'], capture_output=True, text=True)
    if result.returncode:
        print(result.stderr, file=sys.stderr); return result.returncode
    try:
        config = json.loads(result.stdout)
        validate(config['services'], config.get('networks'))
    except (ValueError, KeyError) as error:
        print(str(error), file=sys.stderr); return 1
    print('Merged configuration validated'); return 0


if __name__ == '__main__':
    sys.exit(main())
