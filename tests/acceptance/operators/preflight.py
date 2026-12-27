"""Validate merged Compose before up. Pass exactly the same -p/-f/--env-file options."""
import json, math, re, subprocess, sys
from urllib.parse import urlsplit

HOSTS = ['packcall.api', 'packcall.worker', 'packcall.migrator']
TEST_KEYS = ('TEST_SENDER_MODE', 'TEST_SIMULATE_ERRORS', 'TEST_OPERATOR_URL', 'TEST_OPERATOR_TIMEOUT_SECONDS')


def validate(services):
    environments = set()
    for host in HOSTS:
        values = services[host]['environment']
        if 'TELEGRAM_SEND_MODE' in values:
            raise ValueError('TELEGRAM_SEND_MODE: removed switch must not be passed to hosts')
        environment = str(values.get('PACKCALL_ENVIRONMENT', '')).strip().lower()
        if environment not in ('test', 'prod'):
            raise ValueError('PACKCALL_ENVIRONMENT: invalid merged configuration')
        environments.add(environment)
    if len(environments) != 1:
        raise ValueError('Host configuration must agree on PACKCALL_ENVIRONMENT')
    if environments.pop() == 'prod':
        validate_prod(services)
    else:
        validate_test(services)


def validate_prod(services):
    for host in HOSTS:
        values = services[host]['environment']
        for key in TEST_KEYS:
            if key in values:
                raise ValueError(f'{key}: test settings must not be passed in prod')
        if host != 'packcall.worker' and 'TELEGRAM_BOT_TOKEN' in values:
            raise ValueError('TELEGRAM_BOT_TOKEN must reach only packcall.worker')
    enabled = [str(services[host]['environment'].get('Operators__telegram-bot__Enabled', '')).strip().lower()
               for host in ('packcall.api', 'packcall.worker')]
    if enabled[0] != enabled[1]:
        raise ValueError('Operators:telegram-bot:Enabled must agree between Api and Worker')
    if enabled[0] == 'true':
        for host in ('packcall.api', 'packcall.worker'):
            chat = str(services[host]['environment'].get('TELEGRAM_TEST_CHAT_ID', '')).strip()
            if not re.fullmatch(r'-?[1-9][0-9]*', chat):
                raise ValueError('TELEGRAM_TEST_CHAT_ID: invalid configuration')
        if not str(services['packcall.worker']['environment'].get('TELEGRAM_BOT_TOKEN', '')).strip():
            raise ValueError('TELEGRAM_BOT_TOKEN: missing worker configuration')


def validate_test(services):
    settings = []
    for host in ('packcall.api', 'packcall.worker'):
        values = services[host]['environment']
        if str(values.get('TELEGRAM_BOT_TOKEN', '')).strip():
            raise ValueError('TELEGRAM_BOT_TOKEN is forbidden in test')
        base_url = str(values.get('TELEGRAM_API_BASE_URL', '')).strip()
        if base_url and (urlsplit(base_url).hostname or '').rstrip('.').lower() == 'api.telegram.org':
            raise ValueError('TELEGRAM_API_BASE_URL: real Bot API is forbidden in test')
        mode = str(values.get('TEST_SENDER_MODE', '')).strip().lower()
        if mode not in ('inprocess', 'http'):
            raise ValueError('TEST_SENDER_MODE: invalid merged configuration')
        flag = str(values.get('TEST_SIMULATE_ERRORS', 'false')).strip().lower()
        if flag not in ('true', 'false'):
            raise ValueError('TEST_SIMULATE_ERRORS: invalid configuration')
        url = values.get('TEST_OPERATOR_URL')
        timeout = values.get('TEST_OPERATOR_TIMEOUT_SECONDS', '5')
        if mode == 'http':
            try:
                parsed = urlsplit(url or '')
                if (parsed.scheme not in ('http', 'https') or not parsed.hostname or parsed.username is not None
                        or parsed.password is not None or parsed.path not in ('', '/') or '?' in url or '#' in url
                        or any(c.isspace() for c in url)):
                    raise ValueError()
                parsed.port
            except (ValueError, TypeError):
                raise ValueError('TEST_OPERATOR_URL: invalid configuration') from None
            raw = str(timeout).strip()
            if not re.fullmatch(r'[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?', raw):
                raise ValueError('TEST_OPERATOR_TIMEOUT_SECONDS: invalid configuration')
            seconds = float(raw)
            if not math.isfinite(seconds) or not 0 < seconds <= 30:
                raise ValueError('TEST_OPERATOR_TIMEOUT_SECONDS: invalid configuration')
        settings.append((mode, flag, url, str(timeout)))
    if len(set(settings)) != 1:
        raise ValueError('Host configuration must agree, including URL and timeout')
    if 'TEST_SENDER_MODE' in services['packcall.migrator']['environment']:
        raise ValueError('Migrator must not receive TEST_SENDER_MODE')
    if (settings[0][0] == 'http') != ('packcall.test-email-operator' in services):
        raise ValueError('TEST_SENDER_MODE must agree with the HTTP overlay')


def main():
    result = subprocess.run(['docker', 'compose', *sys.argv[1:], 'config', '--format', 'json'], capture_output=True, text=True)
    if result.returncode:
        print(result.stderr, file=sys.stderr); return result.returncode
    try:
        validate(json.loads(result.stdout)['services'])
    except (ValueError, KeyError) as error:
        print(str(error), file=sys.stderr); return 1
    print('Merged configuration validated'); return 0


if __name__ == '__main__':
    sys.exit(main())
