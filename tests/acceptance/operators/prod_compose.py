"""Prod project acceptance: disabled base without Telegram credentials, isolated project/volume,
marker binding rules, token only at Worker and enabled env switch checked via config only."""
import json
import os
import pathlib
import subprocess as sp
import sys
import time
import uuid

OUT = pathlib.Path('artifacts/acceptance/story-11-1-test-email-operator')
records = []
project = 'packcall-b11-prod-' + uuid.uuid4().hex[:6]
ENVFILE = ['--env-file', 'tests/acceptance/operators/acceptance.env']
BASE_FILES = ['-f', 'docker-compose.prod.yml']
base = ['docker', 'compose', *ENVFILE, '-p', project, *BASE_FILES]
TELEGRAM = 'Operators__telegram__telegram-bot__'
SYNTHETIC_TOKEN = '123:synthetic-acceptance'
env = dict(os.environ)
for key in ['PACKCALL_ENVIRONMENT', 'TELEGRAM_ENABLED', 'TELEGRAM_TEST_CHAT_ID', 'TELEGRAM_TEST_BOT_TOKEN', 'TELEGRAM_BOT_TOKEN',
            'TELEGRAM_SEND_MODE', 'TELEGRAM_API_BASE_URL',
            'TEST_SENDER_MODE', 'TEST_SIMULATE_ERRORS', 'TEST_OPERATOR_URL', 'TEST_OPERATOR_TIMEOUT_SECONDS',
            'DOCKER_REGISTRY', 'POSTGRES_DB', 'POSTGRES_USER', 'POSTGRES_PASSWORD',
            'PACKCALL_API_PORT', 'PACKCALL_UI_PORT']:
    env.pop(key, None)
# Изолированный проект: случайные свободные loopback-порты вместо стабильных 8080/8081.
env['PACKCALL_API_PORT'] = '0'
env['PACKCALL_UI_PORT'] = '0'


def redact(text):
    return text.replace(SYNTHETIC_TOKEN, '<redacted>')


def cmd(args, check=True, timeout=180, run_env=None):
    r = sp.run(args, env=run_env or env, capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=timeout)
    safe_args = [redact(str(argument)) for argument in args]
    records.append(dict(args=safe_args, exit=r.returncode, stdout=redact(r.stdout), stderr=redact(r.stderr)))
    if check and r.returncode:
        raise RuntimeError(str(safe_args) + ': ' + redact(r.stderr[-1000:]))
    return r


def sql(q, database='packcall'):
    return cmd(['docker', 'exec', project + '-packcall.db-1', 'psql', '-U', 'packcall', '-d', database, '-Atc', q]).stdout.strip()


def wait(fn, seconds=60):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        try:
            if fn():
                return
        except Exception:
            pass
        time.sleep(.2)
    raise AssertionError('bounded wait expired')


def run_host(host, environment, database='packcall', extra=()):
    args = ['docker', 'run', '--rm', '--network', project + '_default', '-e', 'PACKCALL_ENVIRONMENT=' + environment,
            '-e', 'ConnectionStrings__Postgres=Host=packcall.db;Database=' + database + ';Username=packcall;Password=packcall']
    return cmd(args + ['packcall' + host] + list(extra), check=False, timeout=90)


def worker_rejected_before_capture(name, extra_env):
    name = project + '-' + name
    args = ['docker', 'run', '-d', '--name', name, '--network', project + '_default',
            '-e', 'PACKCALL_ENVIRONMENT=prod',
            '-e', 'ConnectionStrings__Postgres=Host=packcall.db;Database=packcall;Username=packcall;Password=packcall',
            '-e', TELEGRAM + 'Enabled=true']
    for key, value in extra_env.items():
        args += ['-e', key + '=' + value]
    try:
        cmd(args + ['packcallworker'])
        wait(lambda: json.loads(cmd(['docker', 'inspect', name]).stdout)[0]['State']['Running'] is False, 45)
        state = json.loads(cmd(['docker', 'inspect', name]).stdout)[0]['State']
        logs = cmd(['docker', 'logs', name], check=False)
        output = logs.stdout + logs.stderr
        assert state['ExitCode'] != 0, (name, state, redact(output))
        assert 'Telegram' in output and SYNTHETIC_TOKEN not in output, (name, redact(output))
        assert sql('select count(*) from deliveries') == '0'
        assert sql('select count(*) from delivery_status_journal') == '0'
    finally:
        cmd(['docker', 'rm', '-f', name], check=False)


try:
    merged = json.loads(cmd(base + ['config', '--format', 'json']).stdout)
    config = merged['services']
    # Выключенный prod: Telegram Enabled=false, пустые секреты допустимы, эмуляторов нет, 5 сервисов.
    assert set(config) == {'packcall.api', 'packcall.worker', 'packcall.migrator', 'packcall.db', 'packcall.ui'}
    for host in ['packcall.api', 'packcall.worker']:
        values = config[host]['environment']
        assert values['PACKCALL_ENVIRONMENT'] == 'prod'
        assert values[TELEGRAM + 'Enabled'] == 'false'
        assert 'TELEGRAM_TEST_CHAT_ID' not in values and 'TELEGRAM_TEST_BOT_TOKEN' not in values
        assert not any(key.startswith('TEST_') for key in values), (host, sorted(values))
        assert 'TELEGRAM_SEND_MODE' not in values
        assert not any(key.startswith('Operators__email__') for key in values)
    assert config['packcall.worker']['environment']['TELEGRAM_BOT_TOKEN'] == ''
    assert 'TELEGRAM_BOT_TOKEN' not in config['packcall.api']['environment']
    migrator_values = config['packcall.migrator']['environment']
    assert migrator_values['PACKCALL_ENVIRONMENT'] == 'prod'
    assert not any(key.startswith(('TEST_', 'TELEGRAM_', 'Operators__')) for key in migrator_values)
    assert merged['name'] == project
    assert merged['networks']['default'].get('internal', False) is False
    assert set(merged['networks']) == {'default'}
    assert merged['volumes']['packcall-postgres-data']['name'] == project + '_packcall-postgres-data'
    for name in config:
        assert set(config[name]['networks']) == {'default'}, name
    assert 'packcall.test-email-operator' not in config and 'packcall.test-telegram' not in config
    assert any(port.get('host_ip') == '127.0.0.1' and port.get('target') == 8080
               for port in config['packcall.api']['ports'])
    assert any(port.get('host_ip') == '127.0.0.1' and port.get('target') == 80
               for port in config['packcall.ui']['ports'])
    r = cmd([sys.executable, 'tests/acceptance/operators/preflight.py', '--env-file', 'tests/acceptance/operators/acceptance.env',
             '-p', project, *BASE_FILES], check=False)
    assert r.returncode == 0, redact(r.stderr)
    records[-1]['exit'] = r.returncode

    # Включённый live Telegram через env-переключатель: config only, синтетические реквизиты. Never start this profile.
    fake_env = dict(env, TELEGRAM_ENABLED='true', TELEGRAM_BOT_TOKEN=SYNTHETIC_TOKEN)
    enabled = json.loads(cmd(base + ['config', '--format', 'json'], run_env=fake_env).stdout)['services']
    for host in ['packcall.api', 'packcall.worker']:
        values = enabled[host]['environment']
        assert values['PACKCALL_ENVIRONMENT'] == 'prod'
        assert values[TELEGRAM + 'Enabled'] == 'true'
        assert 'TELEGRAM_TEST_CHAT_ID' not in values and 'TELEGRAM_TEST_BOT_TOKEN' not in values
    assert enabled['packcall.worker']['environment']['TELEGRAM_BOT_TOKEN'] == SYNTHETIC_TOKEN
    assert 'TELEGRAM_BOT_TOKEN' not in enabled['packcall.api']['environment']
    assert 'TELEGRAM_BOT_TOKEN' not in enabled['packcall.migrator']['environment']
    assert 'TELEGRAM_TEST_CHAT_ID' not in enabled['packcall.migrator']['environment']
    assert not any(key.startswith('Operators__email__') for service in enabled.values()
                   for key in (service.get('environment') or {}))
    assert 'packcall.test-email-operator' not in enabled and 'packcall.test-telegram' not in enabled
    r = cmd([sys.executable, 'tests/acceptance/operators/preflight.py', '--env-file', 'tests/acceptance/operators/acceptance.env',
             '-p', project, *BASE_FILES], run_env=fake_env, check=False)
    assert r.returncode == 0, redact(r.stderr)
    records[-1]['exit'] = r.returncode

    # Prod без POSTGRES_PASSWORD: обязательная интерполяция отказывает (env-файл без пароля).
    OUT.mkdir(parents=True, exist_ok=True)
    no_password = OUT / 'no-password.env'
    no_password.write_text('DOCKER_REGISTRY=\n', encoding='utf-8')
    r = cmd(['docker', 'compose', '--env-file', str(no_password), '-p', project, *BASE_FILES, 'config'], check=False)
    assert r.returncode != 0 and 'POSTGRES_PASSWORD' in r.stderr, redact(r.stderr)

    # Start prod without Telegram credentials: Migrator binds prod, Api/Worker become ready.
    cmd(base + ['up', '-d', '--no-build'])
    wait(lambda: cmd(['docker', 'inspect', '-f', '{{.State.ExitCode}}', project + '-packcall.migrator-1']).stdout.strip() == '0')
    assert sql('select environment from packcall_environment') == 'prod'
    for host in ['api', 'worker']:
        wait(lambda: json.loads(cmd(['docker', 'inspect', project + '-packcall.' + host + '-1']).stdout)[0]['State']['Running'])
    wait(lambda: 'Schema ready' in cmd(['docker', 'logs', project + '-packcall.worker-1']).stdout
         and 'Parallelism=' in cmd(['docker', 'logs', project + '-packcall.worker-1']).stdout)
    assert sql('select count(*) from deliveries') == '0'

    # Enabled Worker without a required Telegram credential terminates before capture; never both credentials.
    worker_rejected_before_capture('missing-token-worker', {})
    worker_rejected_before_capture('test-token-worker', {'TELEGRAM_TEST_BOT_TOKEN': SYNTHETIC_TOKEN})

    # A test database in the same instance: bind it via a fresh test Migrator, then refuse prod hosts.
    sql('CREATE DATABASE testdb83')
    r = run_host('migrator', 'test', 'testdb83'); assert r.returncode == 0, r.stderr
    assert sql('select environment from packcall_environment', 'testdb83') == 'test'
    for host in ['api', 'worker', 'migrator']:
        r = run_host(host, 'prod', 'testdb83')
        assert r.returncode == 1 and 'test' in r.stderr and 'prod' in r.stderr, (host, r.stderr)
    assert sql('select count(*) from deliveries', 'testdb83') == '0'
    # Existing database without a marker: refusal until explicit confirmation.
    sql('DELETE FROM packcall_environment', 'testdb83')
    history_before = sql('select count(*) from "__EFMigrationsHistory"', 'testdb83')
    r = run_host('migrator', 'prod', 'testdb83')
    assert r.returncode == 1 and '--confirm-environment=prod' in r.stderr, r.stderr
    assert sql('select count(*) from "__EFMigrationsHistory"', 'testdb83') == history_before
    r = run_host('worker', 'prod', 'testdb83')
    assert r.returncode == 1 and '--confirm-environment=prod' in r.stderr, r.stderr
    r = run_host('migrator', 'prod', 'testdb83', ('--confirm-environment=prod',))
    assert r.returncode == 0, r.stderr
    assert sql('select environment from packcall_environment', 'testdb83') == 'prod'
    # Mismatch is refused always, even with confirmation; the marker is never re-hung automatically.
    r = run_host('migrator', 'test', 'testdb83', ('--confirm-environment=test',))
    assert r.returncode == 1 and 'prod' in r.stderr and 'test' in r.stderr, r.stderr
    assert sql('select environment from packcall_environment', 'testdb83') == 'prod'
    # Compose-level guard: a test project against the prod-bound database fails at Migrator; hosts never start.
    # Смена топологии файлов в одном проекте: down сохраняет том с prod-маркером, up создаёт test-сети заново.
    # --force-recreate спотыкается о пересоздание internal-сети с ещё живым ui-эндпоинтом prod-проекта.
    test_base = ['docker', 'compose', *ENVFILE, '-p', project, '-f', 'docker-compose.test.yml']
    cmd(base + ['down'], check=False)
    r = sp.run(test_base + ['up', '-d', '--no-build'], env=env, capture_output=True, text=True, timeout=180)
    records.append(dict(args=test_base + ['up'], exit=r.returncode, stdout=redact(r.stdout), stderr=redact(r.stderr)))
    assert r.returncode != 0
    wait(lambda: cmd(['docker', 'inspect', '-f', '{{.State.ExitCode}}', project + '-packcall.migrator-1']).stdout.strip() == '1')
    logs = cmd(test_base + ['logs', '--no-color']).stdout
    assert 'bound to PACKCALL_ENVIRONMENT=prod' in logs and 'requires test' in logs
    for host in ['api', 'worker']:
        state = json.loads(cmd(['docker', 'inspect', project + '-packcall.' + host + '-1']).stdout)[0]['State']
        assert not state['Running'] and state['StartedAt'].startswith('0001-')
    wait(lambda: sql('select 1') == '1')
    assert sql('select environment from packcall_environment') == 'prod'
    assert sql('select count(*) from deliveries') == '0'
finally:
    # Финальный сценарий переключает проект на test-топологию (с эмуляторами):
    # остановка через test-файл покрывает оба состава сервисов; тома сохраняются.
    cmd(['docker', 'compose', *ENVFILE, '-p', project, '-f', 'docker-compose.test.yml', 'stop'], check=False)
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / 'prod-compose.json').write_text(json.dumps(records, indent=2, ensure_ascii=False), encoding='utf-8')
print('Prod Compose isolated project/marker/confirmation guard PASS')
