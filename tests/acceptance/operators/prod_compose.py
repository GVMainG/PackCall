"""Prod project acceptance: isolated project/volume, token only at Worker, marker binding rules."""
import subprocess as sp, os, json, uuid, pathlib, time
OUT = pathlib.Path('_bmad-output/implementation-artifacts/story-11-1-test-email-operator'); records = []
project = 'packcall-b11-prod-' + uuid.uuid4().hex[:6]
ENVFILE = ['--env-file', 'tests/acceptance/operators/acceptance.env']
base = ['docker', 'compose', *ENVFILE, '-p', project, '-f', 'docker-compose.yml', '-f', 'docker-compose.prod.yml',
        '-f', 'tests/acceptance/operators/compose.prod-acceptance.yml']
# Synthetic values: the acceptance overlay disables Telegram, so no real Bot API call happens.
env = dict(os.environ, PACKCALL_ENVIRONMENT='prod', TELEGRAM_TEST_CHAT_ID='12345', TELEGRAM_BOT_TOKEN='123:synthetic-acceptance')
for key in ['TEST_SENDER_MODE', 'TEST_SIMULATE_ERRORS', 'TEST_OPERATOR_URL', 'TEST_OPERATOR_TIMEOUT_SECONDS']: env.pop(key, None)


def cmd(args, check=True, timeout=180, run_env=None):
    r = sp.run(args, env=run_env or env, capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=timeout)
    records.append(dict(args=args, exit=r.returncode, stdout=r.stdout, stderr=r.stderr))
    if check and r.returncode: raise RuntimeError(str(args) + ': ' + r.stderr[-1000:])
    return r


def sql(q, database='packcall'): return cmd(['docker', 'exec', project + '-packcall.db-1', 'psql', '-U', 'packcall', '-d', database, '-Atc', q]).stdout.strip()


def wait(fn, seconds=60):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        try:
            if fn(): return
        except Exception: pass
        time.sleep(.2)
    raise AssertionError('bounded wait expired')


def run_host(host, environment, database='packcall', extra=()):
    args = ['docker', 'run', '--rm', '--network', project + '_default', '-e', 'PACKCALL_ENVIRONMENT=' + environment,
            '-e', 'ConnectionStrings__Postgres=Host=packcall.db;Database=' + database + ';Username=packcall;Password=packcall']
    return cmd(args + ['packcall' + host] + list(extra), check=False, timeout=90)


try:
    # Merged configuration: prod everywhere, no TEST_*, token only at Worker.
    config = json.loads(cmd(base + ['config', '--format', 'json']).stdout)['services']
    for host in ['packcall.api', 'packcall.worker', 'packcall.migrator']:
        values = config[host]['environment']
        assert values['PACKCALL_ENVIRONMENT'] == 'prod'
        assert 'TEST_SENDER_MODE' not in values and 'TELEGRAM_SEND_MODE' not in values
    assert 'TELEGRAM_BOT_TOKEN' in config['packcall.worker']['environment']
    assert 'TELEGRAM_BOT_TOKEN' not in config['packcall.api']['environment']
    assert 'TELEGRAM_BOT_TOKEN' not in config['packcall.migrator']['environment']
    assert config['packcall.api']['environment']['TELEGRAM_TEST_CHAT_ID'] == '12345'
    # Fresh isolated project: Migrator binds prod automatically; Api/Worker start after it.
    cmd(base + ['up', '-d', '--no-build'])
    wait(lambda: cmd(['docker', 'inspect', '-f', '{{.State.ExitCode}}', project + '-packcall.migrator-1']).stdout.strip() == '0')
    assert sql('select environment from packcall_environment') == 'prod'
    for host in ['api', 'worker']:
        wait(lambda: json.loads(cmd(['docker', 'inspect', project + '-packcall.' + host + '-1']).stdout)[0]['State']['Running'])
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
    test_base = ['docker', 'compose', *ENVFILE, '-p', project, '-f', 'docker-compose.yml', '-f', 'docker-compose.test.yml']
    test_env = dict(env, PACKCALL_ENVIRONMENT='test', TEST_SENDER_MODE='inprocess')
    r = sp.run(test_base + ['up', '-d', '--no-build', '--force-recreate'], env=test_env, capture_output=True, text=True, timeout=180)
    records.append(dict(args=test_base + ['up'], exit=r.returncode, stdout=r.stdout, stderr=r.stderr))
    assert r.returncode != 0
    wait(lambda: cmd(['docker', 'inspect', '-f', '{{.State.ExitCode}}', project + '-packcall.migrator-1']).stdout.strip() == '1')
    logs = cmd(test_base + ['logs', '--no-color'], run_env=test_env).stdout
    assert 'bound to PACKCALL_ENVIRONMENT=prod' in logs and 'requires test' in logs
    for host in ['api', 'worker']:
        state = json.loads(cmd(['docker', 'inspect', project + '-packcall.' + host + '-1']).stdout)[0]['State']
        assert not state['Running'] and state['StartedAt'].startswith('0001-')
    wait(lambda: sql('select 1') == '1')
    assert sql('select environment from packcall_environment') == 'prod'
    assert sql('select count(*) from deliveries') == '0'
finally:
    cmd(base + ['stop'], check=False)
(OUT / 'prod-compose.json').write_text(json.dumps(records, indent=2)); print('Prod Compose isolated project/marker/confirmation guard PASS')
