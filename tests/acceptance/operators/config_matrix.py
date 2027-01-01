import copy
import json
import os
import pathlib
import subprocess as sp
import sys
import tempfile
import xml.etree.ElementTree as ET

ROOT = pathlib.Path.cwd()
OUT = ROOT / 'artifacts/acceptance/story-11-1-test-email-operator'
ENV_FILE = 'tests/acceptance/operators/acceptance.env'
LOCAL = 'Operators__email__EmailMockAgnostic__'
HTTP = 'Operators__email__EmailMockAgnosticHttp__'
TELEGRAM = 'Operators__telegram__telegram-bot__'
TELEGRAM_LIVE = 'Operators__telegram__telegram-bot-live__'
SYNTHETIC_VALUES = ['123:synthetic-matrix', '124:synthetic-test-live', 'synthetic-smtp-password']
records = []


def clean_env(**extra):
    env = dict(os.environ)
    for key in ['PACKCALL_ENVIRONMENT', 'TEST_SENDER_MODE', 'TEST_SIMULATE_ERRORS', 'TEST_OPERATOR_URL',
                'TEST_OPERATOR_TIMEOUT_SECONDS', 'TELEGRAM_SEND_MODE', 'TELEGRAM_ENABLED', 'TELEGRAM_BOT_TOKEN',
                'TELEGRAM_TEST_CHAT_ID', 'TELEGRAM_TEST_BOT_TOKEN', 'TELEGRAM_API_BASE_URL', 'TELEGRAM_MOCK_PROFILE',
                'DOCKER_REGISTRY', 'POSTGRES_DB', 'POSTGRES_USER', 'POSTGRES_PASSWORD',
                'PACKCALL_API_PORT', 'PACKCALL_UI_PORT']:
        env.pop(key, None)
    env.update(extra)
    return env


def redact(text):
    for value in SYNTHETIC_VALUES:
        text = text.replace(value, '<redacted>')
    return text


def run(args, env, timeout=60, check=False):
    r = sp.run(args, env=env, capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=timeout)
    records.append(dict(args=args, exit=r.returncode, stdout=redact(r.stdout), stderr=redact(r.stderr)))
    if check and r.returncode:
        raise AssertionError((args, redact(r.stderr)))
    return r


def compose(files, env, project=None, extra=(), env_file=ENV_FILE):
    args = ['docker', 'compose', '--env-file', env_file]
    if project:
        args += ['-p', project]
    for name in files:
        args += ['-f', name]
    return run([*args, *extra], env)


def resolved(files, env, project='packcall-b11-config'):
    r = compose(files, env, project, ['config', '--format', 'json'])
    assert r.returncode == 0, r.stderr
    return json.loads(r.stdout)


def preflight(files, env, project='packcall-b11-config'):
    args = [sys.executable, 'tests/acceptance/operators/preflight.py', '--env-file', ENV_FILE,
            '-p', project]
    for name in files:
        args += ['-f', name]
    return run(args, env)


TEST = ['docker-compose.test.yml']
TEST_LIVE = ['docker-compose.test.yml', 'docker-compose.test-live.yml']
PROD = ['docker-compose.prod.yml']


def operator_env(service):
    values = service.get('environment') or {}
    return {key: value for key, value in values.items()
            if key.startswith('Operators__') or key in
            ('PACKCALL_ENVIRONMENT', 'TELEGRAM_API_BASE_URL', 'TELEGRAM_BOT_TOKEN',
             'TELEGRAM_TEST_BOT_TOKEN', 'TELEGRAM_TEST_CHAT_ID')}


def normalized(config):
    services = config['services']
    return {
        'services': sorted(services),
        'operator_env': {name: operator_env(service) for name, service in services.items()
                         if name in ('packcall.api', 'packcall.worker', 'packcall.migrator')},
        'networks': {name: sorted((service.get('networks') or {}).keys())
                     for name, service in services.items()},
        'network_internal': {name: bool(node.get('internal', False))
                             for name, node in (config.get('networks') or {}).items()},
        'loopback_api': sorted((port.get('host_ip'), port.get('target'))
                               for port in services['packcall.api'].get('ports') or []
                               if port.get('host_ip') == '127.0.0.1'),
        'depends_on': {name: {dep: details.get('condition')
                              for dep, details in (service.get('depends_on') or {}).items()}
                       for name, service in services.items()},
    }


def assert_no_legacy_or_secrets(services):
    for host in ('packcall.api', 'packcall.worker', 'packcall.migrator'):
        env = services[host].get('environment') or {}
        assert 'TELEGRAM_SEND_MODE' not in env
        assert not any(key.startswith('TEST_') for key in env), sorted(env)
        assert not any(key.startswith(prefix) for key in env for prefix in (
            'Operators__EmailMockAgnostic__', 'Operators__EmailMockAgnosticHttp__',
            'Operators__telegram-bot__')), sorted(env)
    assert 'TELEGRAM_BOT_TOKEN' not in services['packcall.api'].get('environment', {})
    assert 'TELEGRAM_BOT_TOKEN' not in services['packcall.migrator'].get('environment', {})
    for host in ('packcall.api', 'packcall.worker', 'packcall.migrator'):
        assert 'TELEGRAM_TEST_BOT_TOKEN' not in services[host].get('environment', {})


def loopback_ports(service, target):
    return [port for port in service.get('ports') or []
            if port.get('host_ip') == '127.0.0.1' and port.get('target') == target]


test_env = clean_env()
prod_env = clean_env(POSTGRES_PASSWORD='packcall')

# Полный тестовый профиль: 7 сервисов, оба Email и Telegram включены, панель на edge, стабильные порты.
full = resolved(TEST, test_env, 'packcall-b11-config-full')
full_services = full['services']
assert set(full_services) == {'packcall.api', 'packcall.worker', 'packcall.migrator', 'packcall.db',
                              'packcall.test-email-operator', 'packcall.test-telegram', 'packcall.ui'}
for host in ('packcall.api', 'packcall.worker'):
    env = full_services[host]['environment']
    assert env['PACKCALL_ENVIRONMENT'] == 'test'
    assert env[LOCAL + 'Enabled'] == env[HTTP + 'Enabled'] == env[TELEGRAM + 'Enabled'] == 'true'
    assert env[TELEGRAM_LIVE + 'Enabled'] == 'false'
    assert env[LOCAL + 'SimulateErrors'] == env[HTTP + 'SimulateErrors'] == 'false'
    assert env[HTTP + 'Url'] == 'http://packcall.test-email-operator:8000'
    assert env[HTTP + 'TimeoutSeconds'] == '5'
    assert env['TELEGRAM_API_BASE_URL'] == 'http://packcall.test-telegram:8000'
    assert 'TELEGRAM_BOT_TOKEN' not in env and 'TELEGRAM_TEST_CHAT_ID' not in env
assert_no_legacy_or_secrets(full_services)
migrator_env = full_services['packcall.migrator']['environment']
assert migrator_env['PACKCALL_ENVIRONMENT'] == 'test'
assert not any(key.startswith(('Operators__', 'TELEGRAM_')) or key.startswith('TEST_') for key in migrator_env)
for emulator in ('packcall.test-email-operator', 'packcall.test-telegram'):
    assert full_services['packcall.worker']['depends_on'][emulator]['condition'] == 'service_healthy'
assert set((full_services['packcall.api'].get('networks') or {}).keys()) == {'default', 'edge'}
assert set((full_services['packcall.ui'].get('networks') or {}).keys()) == {'edge'}
for service in ('packcall.worker', 'packcall.migrator', 'packcall.db',
                'packcall.test-email-operator', 'packcall.test-telegram'):
    assert set((full_services[service].get('networks') or {}).keys()) == {'default'}
assert full['networks']['default']['internal'] is True
assert full['networks']['edge'].get('internal', False) is False
assert set(full['networks']) == {'default', 'edge'}
assert loopback_ports(full_services['packcall.api'], 8080)[0]['published'] == '8080'
assert loopback_ports(full_services['packcall.ui'], 80)[0]['published'] == '8081'
assert not full_services['packcall.ui'].get('environment'), 'панель не должна иметь предметных настроек'
assert preflight(TEST, dict(test_env, TEST_SENDER_MODE='unused')).returncode == 0

# Реальный Test включается только явным override: fake остаётся, live получает отдельный токен и edge.
live_env = clean_env(TELEGRAM_TEST_BOT_TOKEN='124:synthetic-test-live',
                   TELEGRAM_SMTP_HOST='smtp.example.test', TELEGRAM_SMTP_FROM='registration@example.test',
                   TELEGRAM_SMTP_PASSWORD='synthetic-smtp-password')
live = resolved(TEST_LIVE, live_env, 'packcall-b11-config-test-live')
live_services = live['services']
for host in ('packcall.api', 'packcall.worker'):
    env = live_services[host]['environment']
    assert env[TELEGRAM + 'Enabled'] == env[TELEGRAM_LIVE + 'Enabled'] == 'true'
    assert 'TELEGRAM_BOT_TOKEN' not in env and 'TELEGRAM_TEST_CHAT_ID' not in env
assert live_services['packcall.worker']['environment']['TELEGRAM_TEST_BOT_TOKEN'] == '124:synthetic-test-live'
assert 'TELEGRAM_TEST_BOT_TOKEN' not in live_services['packcall.api']['environment']
assert 'TELEGRAM_TEST_BOT_TOKEN' not in live_services['packcall.migrator']['environment']
assert live_services['packcall.worker']['environment']['TELEGRAM_SMTP_HOST'] == 'smtp.example.test'
assert live_services['packcall.worker']['environment']['TELEGRAM_SMTP_FROM'] == 'registration@example.test'
assert live_services['packcall.worker']['environment']['TELEGRAM_SMTP_PASSWORD'] == 'synthetic-smtp-password'
for host in ('packcall.api', 'packcall.migrator'):
    assert not any(key.startswith('TELEGRAM_SMTP_') for key in live_services[host]['environment'])
assert set((live_services['packcall.worker'].get('networks') or {}).keys()) == {'default', 'edge'}
assert set((live_services['packcall.api'].get('networks') or {}).keys()) == {'default', 'edge'}
for service in ('packcall.migrator', 'packcall.db', 'packcall.test-email-operator', 'packcall.test-telegram'):
    assert set((live_services[service].get('networks') or {}).keys()) == {'default'}
assert live['networks']['default']['internal'] is True
assert preflight(TEST_LIVE, live_env, 'packcall-b11-config-test-live').returncode == 0
missing_live_token = compose(TEST_LIVE, clean_env(), 'packcall-b11-config-test-live-missing', ['config'])
assert missing_live_token.returncode != 0 and 'TELEGRAM_TEST_BOT_TOKEN' in missing_live_token.stderr

# TEST_SIMULATE_ERRORS достигает только canonical Email-настроек; пустое/отсутствующее значение = false.
for value in [None, '', 'false', 'true']:
    env = dict(test_env)
    if value is None:
        env.pop('TEST_SIMULATE_ERRORS', None)
    else:
        env['TEST_SIMULATE_ERRORS'] = value
    expected = value if value in ('true', 'false') else 'false'
    config = resolved(TEST, env)['services']
    for host in ('packcall.api', 'packcall.worker'):
        actual = config[host]['environment']
        assert actual[LOCAL + 'SimulateErrors'] == expected, (host, value, actual)
        assert actual[HTTP + 'SimulateErrors'] == expected
        assert 'TEST_SIMULATE_ERRORS' not in actual
    assert 'TEST_SIMULATE_ERRORS' not in config['packcall.migrator']['environment']

# Порты 0: случайные свободные loopback-порты для параллельных приёмочных стендов.
zero = resolved(TEST, dict(test_env, PACKCALL_API_PORT='0', PACKCALL_UI_PORT='0'))
assert loopback_ports(zero['services']['packcall.api'], 8080)[0]['published'] == '0'
assert loopback_ports(zero['services']['packcall.ui'], 80)[0]['published'] == '0'

# Отрицательные проверки preflight через реальную интерполяцию Compose.
for env in (
        dict(test_env, TEST_SIMULATE_ERRORS='garbage'),
        dict(test_env, TEST_OPERATOR_URL='http://operator:8000/?query=marker'),
        dict(test_env, TEST_OPERATOR_TIMEOUT_SECONDS='31'),
        dict(test_env, TEST_OPERATOR_TIMEOUT_SECONDS='NaN'),
):
    r = preflight(TEST, env)
    assert r.returncode == 1, (env, r.stdout, r.stderr)
    assert 'secret' not in r.stderr and 'secret' not in r.stdout
invalid_url = resolved(TEST, dict(test_env, TEST_OPERATOR_URL='http://operator:8000/?query=marker'))
for host in ('packcall.api', 'packcall.worker'):
    assert invalid_url['services'][host]['environment'][HTTP + 'Url'] == 'http://operator:8000/?query=marker'

# Standalone guard checks on the published host images (built by run.py).
UNUSED_DB = 'Host=localhost;Database=unused;Username=unused;Password=unused'
standalone_env = clean_env(PACKCALL_ENVIRONMENT='test')
for host in ['api', 'worker', 'migrator']:
    image = 'packcall' + host

    def docker_run(config, extra=()):
        args = ['docker', 'run', '--rm', '--network', 'none']
        for key, value in config.items():
            args += ['-e', key + '=' + value]
        return run(args + [image, *extra], standalone_env)

    for value in [None, '', '   ', 'stage']:
        config = {'PACKCALL_ENVIRONMENT': 'test'}
        if value is None:
            config.pop('PACKCALL_ENVIRONMENT')
        else:
            config['PACKCALL_ENVIRONMENT'] = value
        r = docker_run(config)
        assert r.returncode == 1 and 'PACKCALL_ENVIRONMENT:' in r.stderr, (host, value, r.stderr)
    for mode in ['disabled', 'fake', 'live', 'bogus']:
        r = docker_run({'PACKCALL_ENVIRONMENT': 'test', 'TELEGRAM_SEND_MODE': mode})
        assert r.returncode == 1 and 'TELEGRAM_SEND_MODE' in r.stderr and 'PACKCALL_ENVIRONMENT=test|prod' in r.stderr, (host, mode)
    r = docker_run({'PACKCALL_ENVIRONMENT': 'prod'})
    assert r.returncode == 1 and 'InvalidOperationException' in r.stderr, (host, r.stderr)
    if host != 'migrator':
        r = docker_run({'PACKCALL_ENVIRONMENT': 'prod', 'TEST_SENDER_MODE': 'inprocess',
                        'ConnectionStrings__Postgres': UNUSED_DB})
        assert r.returncode == 1 and 'TEST_SENDER_MODE' in r.stderr and 'email/EmailMockAgnostic' in r.stderr, (host, r.stderr)
        r = docker_run({'PACKCALL_ENVIRONMENT': 'prod', LOCAL + 'Enabled': 'true',
                        'ConnectionStrings__Postgres': UNUSED_DB})
        assert r.returncode == 1 and 'email/EmailMockAgnostic' in r.stderr, (host, r.stderr)
    r = run(['docker', 'run', '--rm', '--network', 'none', '-e', 'PACKCALL_ENVIRONMENT=test',
             '-e', 'TEST_SENDER_MODE=unknown', image, '--TEST_SENDER_MODE=inprocess'], standalone_env)
    assert r.returncode == 1 and 'InvalidOperationException' in r.stderr and 'TEST_SENDER_MODE:' not in r.stderr, (host, r.stderr)
    for standard in ['Development', 'Production']:
        r = docker_run({'PACKCALL_ENVIRONMENT': 'test', 'TEST_SENDER_MODE': 'inprocess',
                        'ConnectionStrings__Postgres': '', 'DOTNET_ENVIRONMENT': standard,
                        'ASPNETCORE_ENVIRONMENT': standard})
        assert r.returncode == 1 and 'InvalidOperationException' in r.stderr, (host, standard)

# Имена проектов и prod-матрица: выключенный Telegram по умолчанию, пустые секреты допустимы.
unnamed_test = resolved(TEST, test_env, None)
unnamed_prod = resolved(PROD, prod_env, None)
assert unnamed_test['name'] == 'packcall-test'
assert unnamed_prod['name'] == 'packcall-prod'
prod = resolved(PROD, prod_env, 'packcall-b11-config-prod')
prod_services = prod['services']
assert set(prod_services) == {'packcall.api', 'packcall.worker', 'packcall.migrator', 'packcall.db', 'packcall.ui'}
api_env = prod_services['packcall.api']['environment']
assert api_env['PACKCALL_ENVIRONMENT'] == 'prod'
assert api_env['ASPNETCORE_HTTP_PORTS'] == '8080'
assert api_env[TELEGRAM + 'Enabled'] == 'false'
assert 'TELEGRAM_BOT_TOKEN' not in api_env
assert 'TELEGRAM_TEST_BOT_TOKEN' not in api_env and 'TELEGRAM_TEST_CHAT_ID' not in api_env
worker_env = prod_services['packcall.worker']['environment']
assert worker_env[TELEGRAM + 'Enabled'] == 'false' and worker_env['TELEGRAM_BOT_TOKEN'] == ''
assert 'TELEGRAM_TEST_BOT_TOKEN' not in worker_env and 'TELEGRAM_TEST_CHAT_ID' not in worker_env
assert set(prod_services['packcall.migrator']['environment']) == {'PACKCALL_ENVIRONMENT', 'ConnectionStrings__Postgres'}
assert not any(key.startswith(('Operators__email__', 'TEST_')) for host in
               ('packcall.api', 'packcall.worker', 'packcall.migrator')
               for key in prod_services[host]['environment'])
assert 'packcall.test-email-operator' not in prod_services and 'packcall.test-telegram' not in prod_services
assert prod['networks']['default'].get('internal', False) is False
assert set(prod['networks']) == {'default'}
for name, service in prod_services.items():
    assert set((service.get('networks') or {}).keys()) == {'default'}, name
assert loopback_ports(prod_services['packcall.api'], 8080)[0]['published'] == '8080'
assert loopback_ports(prod_services['packcall.ui'], 80)[0]['published'] == '8081'
assert preflight(PROD, prod_env).returncode == 0

# Включённый live Telegram через env-переключатель: prod-токен только Worker, чаты не ограничены.
enabled_env = dict(prod_env, TELEGRAM_ENABLED='true', TELEGRAM_BOT_TOKEN='123:synthetic-matrix',
                   TELEGRAM_SMTP_HOST='smtp.example.test', TELEGRAM_SMTP_FROM='registration@example.test',
                   TELEGRAM_SMTP_PASSWORD='synthetic-smtp-password')
enabled = resolved(PROD, enabled_env, 'packcall-b11-config-prod-enabled')
enabled_services = enabled['services']
for host in ('packcall.api', 'packcall.worker'):
    env = enabled_services[host]['environment']
    assert env['PACKCALL_ENVIRONMENT'] == 'prod'
    assert env[TELEGRAM + 'Enabled'] == 'true'
    assert 'TELEGRAM_TEST_CHAT_ID' not in env and 'TELEGRAM_TEST_BOT_TOKEN' not in env
assert enabled_services['packcall.worker']['environment']['TELEGRAM_BOT_TOKEN'] == '123:synthetic-matrix'
assert 'TELEGRAM_BOT_TOKEN' not in enabled_services['packcall.api']['environment']
assert 'TELEGRAM_BOT_TOKEN' not in enabled_services['packcall.migrator']['environment']
assert 'TELEGRAM_TEST_CHAT_ID' not in enabled_services['packcall.migrator']['environment']
assert 'TELEGRAM_TEST_BOT_TOKEN' not in enabled_services['packcall.migrator']['environment']
assert enabled_services['packcall.worker']['environment']['TELEGRAM_SMTP_PASSWORD'] == 'synthetic-smtp-password'
for host in ('packcall.api', 'packcall.migrator'):
    assert not any(key.startswith('TELEGRAM_SMTP_') for key in enabled_services[host]['environment'])
assert not any(key.startswith('Operators__email__') for host in enabled_services.values()
               for key in (host.get('environment') or {}))
assert 'packcall.test-email-operator' not in enabled_services and 'packcall.test-telegram' not in enabled_services
assert set(enabled['networks']) == {'default'} and enabled['networks']['default'].get('internal', False) is False
assert preflight(PROD, enabled_env).returncode == 0

# Prod без POSTGRES_PASSWORD: обязательная интерполяция отказывает (env-файл без пароля).
with tempfile.TemporaryDirectory() as directory:
    no_password = pathlib.Path(directory) / 'no-password.env'
    no_password.write_text('DOCKER_REGISTRY=\n', encoding='utf-8')
    r = compose(PROD, clean_env(), 'packcall-b11-config-prod-missing', ['config'], env_file=str(no_password))
    assert r.returncode != 0 and 'POSTGRES_PASSWORD' in r.stderr, r.stderr

# Visual Studio: база test-файл, env-шаблон, без дополнительных файлов; паритет с CLI test+override.
dcproj = ET.parse(ROOT / 'docker-compose.dcproj')
properties = {node.tag: (node.text or '').strip() for node in dcproj.findall('./PropertyGroup/*')}
assert properties['DockerComposeBaseFilePath'] == 'docker-compose.test.yml'
assert 'AdditionalComposeFilePaths' not in properties
vs_env_file = properties['DockerComposeEnvFilePath']
vs_project = properties['DockerComposeProjectName']
assert vs_env_file == 'docker-compose.env'
assert vs_project == 'packcall-test-vs'
assert (ROOT / vs_env_file).is_file()
vs_base_env = clean_env()
# CLI использует тот же env-файл, что и Visual Studio, плюс служебный override.
r = run(['docker', 'compose', '--env-file', vs_env_file, '-p', 'packcall-b11-vs-cli',
         '-f', 'docker-compose.test.yml', '-f', 'docker-compose.override.yml',
         'config', '--format', 'json'], vs_base_env)
assert r.returncode == 0, r.stderr
vs_cli = json.loads(r.stdout)
for mode in ('debug', 'release'):
    overlay = f'obj/Docker/docker-compose.vs.{mode}.g.yml'
    assert (ROOT / overlay).is_file(), overlay
    vs_files = ['docker-compose.test.yml', 'docker-compose.override.yml', overlay]
    r = run(['docker', 'compose', '--env-file', vs_env_file, '-p', vs_project,
             *[item for name in vs_files for item in ('-f', name)], 'config', '--format', 'json'], vs_base_env)
    assert r.returncode == 0, (mode, r.stderr)
    vs_config = json.loads(r.stdout)
    assert normalized(vs_config) == normalized(vs_cli), (mode, normalized(vs_config), normalized(vs_cli))
    # Двойной публикации порта 8080 нет: стабильный порт уже в test-файле, override его не добавляет.
    api_ports = vs_config['services']['packcall.api'].get('ports') or []
    assert len([port for port in api_ports if port.get('target') == 8080]) == 1, (mode, api_ports)
    assert any(port.get('host_ip') == '127.0.0.1' and port.get('target') == 8080 for port in api_ports), mode
    p = run([sys.executable, 'tests/acceptance/operators/preflight.py', '--env-file', vs_env_file,
             '-p', vs_project, *[item for name in vs_files for item in ('-f', name)]], vs_base_env)
    assert p.returncode == 0, (mode, p.stderr)
assert normalized(vs_cli) == normalized(full)

OUT.mkdir(parents=True, exist_ok=True)
(OUT / 'configuration-matrix.json').write_text(json.dumps(records, indent=2, ensure_ascii=False), encoding='utf-8')
print('Configuration matrix PASS')
