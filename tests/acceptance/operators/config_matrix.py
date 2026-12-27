import copy
import json
import os
import pathlib
import subprocess as sp
import sys
import xml.etree.ElementTree as ET

ROOT = pathlib.Path.cwd()
OUT = ROOT / '_bmad-output/implementation-artifacts/story-11-1-test-email-operator'
ENV_FILE = 'tests/acceptance/operators/acceptance.env'
LOCAL = 'Operators__email__EmailMockAgnostic__'
HTTP = 'Operators__email__EmailMockAgnosticHttp__'
TELEGRAM = 'Operators__telegram__telegram-bot__'
SYNTHETIC_VALUES = ['123:synthetic-matrix']
records = []


def clean_env(**extra):
    env = dict(os.environ)
    for key in ['PACKCALL_ENVIRONMENT', 'TEST_SENDER_MODE', 'TEST_SIMULATE_ERRORS', 'TEST_OPERATOR_URL',
                'TEST_OPERATOR_TIMEOUT_SECONDS', 'TELEGRAM_SEND_MODE', 'TELEGRAM_BOT_TOKEN',
                'TELEGRAM_TEST_CHAT_ID', 'TELEGRAM_API_BASE_URL', 'TELEGRAM_MOCK_PROFILE',
                'DOCKER_REGISTRY', 'POSTGRES_DB', 'POSTGRES_USER', 'POSTGRES_PASSWORD']:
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


def compose(files, env, project=None, extra=()):
    args = ['docker', 'compose', '--env-file', ENV_FILE]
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


BASE = ['docker-compose.yml']
TEST = ['docker-compose.yml', 'docker-compose.test.yml']
TEST_HTTP = ['docker-compose.yml', 'docker-compose.test.yml', 'docker-compose.test-http.yml']
TEST_FULL = ['docker-compose.yml', 'docker-compose.test.yml', 'docker-compose.test-http.yml',
             'docker-compose.test-telegram.yml']
PROD = ['docker-compose.yml', 'docker-compose.prod.yml']
PROD_TELEGRAM = ['docker-compose.yml', 'docker-compose.prod.yml', 'docker-compose.prod-telegram.yml']


def operator_env(service):
    values = service.get('environment') or {}
    return {key: value for key, value in values.items()
            if key.startswith('Operators__') or key in
            ('PACKCALL_ENVIRONMENT', 'TELEGRAM_API_BASE_URL', 'TELEGRAM_BOT_TOKEN', 'TELEGRAM_TEST_CHAT_ID')}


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


test_env = clean_env(PACKCALL_ENVIRONMENT='test')
prod_env = clean_env(PACKCALL_ENVIRONMENT='prod')

# Canonical CLI profile: local Email only, no mode or legacy TEST_* passed to hosts.
local = resolved(TEST, test_env, 'packcall-b11-config-local')
assert local['services']['packcall.api']['environment'][LOCAL + 'Enabled'] == 'true'
assert local['services']['packcall.worker']['environment'][LOCAL + 'Enabled'] == 'true'
assert local['services']['packcall.api']['environment'][LOCAL + 'SimulateErrors'] == 'false'
assert local['services']['packcall.worker']['environment'][LOCAL + 'SimulateErrors'] == 'false'
assert_no_legacy_or_secrets(local['services'])
for host in ('packcall.api', 'packcall.worker'):
    env = local['services'][host]['environment']
    assert env['PACKCALL_ENVIRONMENT'] == 'test'
    assert not any(key.startswith(HTTP) or key.startswith(TELEGRAM) or key.startswith('TELEGRAM_')
                   for key in env), sorted(env)
assert 'packcall.test-email-operator' not in local['services']
assert 'packcall.test-telegram' not in local['services']
assert set((local['services']['packcall.api'].get('networks') or {}).keys()) == {'default', 'edge'}
for service in ('packcall.worker', 'packcall.migrator', 'packcall.db'):
    assert set((local['services'][service].get('networks') or {}).keys()) == {'default'}
assert local['networks']['default']['internal'] is True
assert local['networks']['edge'].get('internal', False) is False
migrator_env = local['services']['packcall.migrator']['environment']
assert migrator_env['PACKCALL_ENVIRONMENT'] == 'test'
assert not any(key.startswith(('Operators__', 'TELEGRAM_')) or key.startswith('TEST_') for key in migrator_env)
assert preflight(TEST, dict(test_env, TEST_SENDER_MODE='unused')).returncode == 0

# TEST_SIMULATE_ERRORS reaches both canonical Email settings only; empty/default means false.
for value in [None, '', 'false', 'true']:
    env = dict(test_env)
    if value is None:
        env.pop('TEST_SIMULATE_ERRORS', None)
    else:
        env['TEST_SIMULATE_ERRORS'] = value
    expected = value if value in ('true', 'false') else 'false'
    for files in (TEST, TEST_HTTP):
        config = resolved(files, env)['services']
        for host in ('packcall.api', 'packcall.worker'):
            actual = config[host]['environment']
            assert actual[LOCAL + 'SimulateErrors'] == expected, (files, host, value, actual)
            if files is TEST_HTTP:
                assert actual[HTTP + 'SimulateErrors'] == expected
            assert 'TEST_SIMULATE_ERRORS' not in actual
        assert 'TEST_SIMULATE_ERRORS' not in config['packcall.migrator']['environment']

# HTTP overlay: both Email operators enabled with equal open settings and healthy dependency.
both = resolved(TEST_HTTP, test_env, 'packcall-b11-config-http')
both_services = both['services']
for host in ('packcall.api', 'packcall.worker'):
    env = both_services[host]['environment']
    assert env['PACKCALL_ENVIRONMENT'] == 'test'
    assert env[LOCAL + 'Enabled'] == env[HTTP + 'Enabled'] == 'true'
    assert env[LOCAL + 'SimulateErrors'] == env[HTTP + 'SimulateErrors'] == 'false'
    assert env[HTTP + 'Url'] == 'http://packcall.test-email-operator:8000'
    assert env[HTTP + 'TimeoutSeconds'] == '5'
    assert not any(key.startswith(TELEGRAM) or key.startswith('TELEGRAM_') for key in env)
assert_no_legacy_or_secrets(both_services)
assert both_services['packcall.worker']['depends_on']['packcall.test-email-operator']['condition'] == 'service_healthy'
assert 'packcall.test-email-operator' in both_services
assert 'packcall.test-telegram' not in both_services
for service in ('packcall.worker', 'packcall.migrator', 'packcall.test-email-operator'):
    assert set((both_services[service].get('networks') or {}).keys()) == {'default'}
assert preflight(TEST_HTTP, test_env).returncode == 0

# Full CLI test profile: Telegram canonical + emulator, no token, loopback API, only Api on edge.
full = resolved(TEST_FULL, test_env, 'packcall-b11-config-full')
full_services = full['services']
for host in ('packcall.api', 'packcall.worker'):
    env = full_services[host]['environment']
    assert env[TELEGRAM + 'Enabled'] == 'true'
    assert env['TELEGRAM_API_BASE_URL'] == 'http://packcall.test-telegram:8000'
    assert 'TELEGRAM_BOT_TOKEN' not in env
    assert 'TELEGRAM_TEST_CHAT_ID' not in env
assert_no_legacy_or_secrets(full_services)
assert full_services['packcall.worker']['depends_on']['packcall.test-email-operator']['condition'] == 'service_healthy'
assert full_services['packcall.worker']['depends_on']['packcall.test-telegram']['condition'] == 'service_healthy'
assert 'packcall.test-telegram' in full_services
assert any(port.get('host_ip') == '127.0.0.1' and port.get('target') == 8080
           for port in full_services['packcall.api']['ports'])
assert set((full_services['packcall.test-telegram'].get('networks') or {}).keys()) == {'default'}
assert preflight(TEST_FULL, test_env).returncode == 0

# Preflight negatives through real Compose interpolation.
for files, env in (
        (TEST, dict(test_env, TEST_SIMULATE_ERRORS='garbage')),
        (TEST_HTTP, dict(test_env, TEST_SIMULATE_ERRORS='garbage')),
        (TEST_HTTP, dict(test_env, TEST_OPERATOR_URL='http://operator:8000/?query=marker')),
        (TEST_HTTP, dict(test_env, TEST_OPERATOR_TIMEOUT_SECONDS='31')),
        (TEST_HTTP, dict(test_env, TEST_OPERATOR_TIMEOUT_SECONDS='NaN')),
):
    r = preflight(files, env)
    assert r.returncode == 1, (files, env, r.stdout, r.stderr)
    assert 'secret' not in r.stderr and 'secret' not in r.stdout
invalid_url = resolved(TEST_HTTP, dict(test_env, TEST_OPERATOR_URL='http://operator:8000/?query=marker'))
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

# Project names and prod config matrix.
unnamed_test = resolved(TEST, test_env, None)
unnamed_prod = resolved(PROD, prod_env, None)
assert unnamed_test['name'] == 'packcall-test'
assert unnamed_prod['name'] == 'packcall-prod'
prod = resolved(PROD, prod_env, 'packcall-b11-config-prod')
assert prod['services']['packcall.api']['environment'] == {
    'PACKCALL_ENVIRONMENT': 'prod', 'ASPNETCORE_HTTP_PORTS': '8080',
    'ConnectionStrings__Postgres': prod['services']['packcall.api']['environment']['ConnectionStrings__Postgres']}
assert set(prod['services']['packcall.worker']['environment']) == {'PACKCALL_ENVIRONMENT', 'ConnectionStrings__Postgres'}
assert set(prod['services']['packcall.migrator']['environment']) == {'PACKCALL_ENVIRONMENT', 'ConnectionStrings__Postgres'}
assert not any(key.startswith(('Operators__', 'TELEGRAM_')) for host in
               ('packcall.api', 'packcall.worker', 'packcall.migrator')
               for key in prod['services'][host]['environment'])
assert 'packcall.test-email-operator' not in prod['services'] and 'packcall.test-telegram' not in prod['services']
assert prod['networks']['default'].get('internal', False) is False
assert set(prod['networks']) == {'default'}
for name, service in prod['services'].items():
    assert set((service.get('networks') or {}).keys()) == {'default'}, name
assert any(port.get('host_ip') == '127.0.0.1' and port.get('target') == 8080
           for port in prod['services']['packcall.api']['ports'])
assert preflight(PROD, prod_env).returncode == 0

enabled_env = dict(prod_env, TELEGRAM_TEST_CHAT_ID='12345', TELEGRAM_BOT_TOKEN='123:synthetic-matrix')
enabled = resolved(PROD_TELEGRAM, enabled_env, 'packcall-b11-config-prod-enabled')
enabled_services = enabled['services']
for host in ('packcall.api', 'packcall.worker'):
    env = enabled_services[host]['environment']
    assert env['PACKCALL_ENVIRONMENT'] == 'prod'
    assert env[TELEGRAM + 'Enabled'] == 'true'
    assert env['TELEGRAM_TEST_CHAT_ID'] == '12345'
assert enabled_services['packcall.worker']['environment']['TELEGRAM_BOT_TOKEN'] == '123:synthetic-matrix'
assert 'TELEGRAM_BOT_TOKEN' not in enabled_services['packcall.api']['environment']
assert 'TELEGRAM_BOT_TOKEN' not in enabled_services['packcall.migrator']['environment']
assert 'TELEGRAM_TEST_CHAT_ID' not in enabled_services['packcall.migrator']['environment']
assert not any(key.startswith('Operators__email__') for host in enabled_services.values()
               for key in (host.get('environment') or {}))
assert 'packcall.test-email-operator' not in enabled_services and 'packcall.test-telegram' not in enabled_services
assert set(enabled['networks']) == {'default'} and enabled['networks']['default'].get('internal', False) is False
assert preflight(PROD_TELEGRAM, enabled_env).returncode == 0
for missing_env, expected_key in (
        (prod_env, 'TELEGRAM_TEST_CHAT_ID'),
        (dict(prod_env, TELEGRAM_TEST_CHAT_ID='12345'), 'TELEGRAM_BOT_TOKEN'),
        (dict(prod_env, TELEGRAM_BOT_TOKEN='123:synthetic-matrix'), 'TELEGRAM_TEST_CHAT_ID'),
):
    r = compose(PROD_TELEGRAM, missing_env, 'packcall-b11-config-prod-missing', ['config'])
    assert r.returncode != 0 and expected_key in r.stderr, (expected_key, r.stderr)

# Visual Studio: read env file, project name and real additional file order from dcproj.
dcproj = ET.parse(ROOT / 'docker-compose.dcproj')
properties = {node.tag: (node.text or '').strip() for node in dcproj.findall('./PropertyGroup/*')}
vs_env_file = properties['DockerComposeEnvFilePath']
vs_project = properties['DockerComposeProjectName']
additional = properties['AdditionalComposeFilePaths'].split(';')
assert vs_env_file == 'docker-compose.test-http.env'
assert vs_project == 'packcall-test-vs'
assert additional == ['docker-compose.test.yml', 'docker-compose.test-http.yml', 'docker-compose.test-telegram.yml']
assert (ROOT / vs_env_file).is_file()
vs_base_env = clean_env()
# The CLI path uses the same env file as Visual Studio for an exact open-setting comparison.
r = run(['docker', 'compose', '--env-file', vs_env_file, '-p', 'packcall-b11-vs-cli',
         '-f', 'docker-compose.yml', *[item for name in additional for item in ('-f', name)],
         'config', '--format', 'json'], vs_base_env)
assert r.returncode == 0, r.stderr
vs_cli = json.loads(r.stdout)
for mode in ('debug', 'release'):
    overlay = f'obj/Docker/docker-compose.vs.{mode}.g.yml'
    assert (ROOT / overlay).is_file(), overlay
    vs_files = ['docker-compose.yml', *additional, 'docker-compose.override.yml', overlay]
    r = run(['docker', 'compose', '--env-file', vs_env_file, '-p', vs_project,
             *[item for name in vs_files for item in ('-f', name)], 'config', '--format', 'json'], vs_base_env)
    assert r.returncode == 0, (mode, r.stderr)
    vs_config = json.loads(r.stdout)
    assert normalized(vs_config) == normalized(vs_cli), (mode, normalized(vs_config), normalized(vs_cli))
    assert any(port.get('host_ip') == '127.0.0.1' and port.get('target') == 8080
               for port in vs_config['services']['packcall.api']['ports']), mode
    p = run([sys.executable, 'tests/acceptance/operators/preflight.py', '--env-file', vs_env_file,
             '-p', vs_project, *[item for name in vs_files for item in ('-f', name)]], vs_base_env)
    assert p.returncode == 0, (mode, p.stderr)
assert normalized(vs_cli) == normalized(full)

OUT.mkdir(parents=True, exist_ok=True)
(OUT / 'configuration-matrix.json').write_text(json.dumps(records, indent=2, ensure_ascii=False), encoding='utf-8')
print('Configuration matrix PASS')
