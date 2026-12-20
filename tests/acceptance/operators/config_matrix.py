import os, subprocess as sp, json, pathlib
OUT = pathlib.Path('_bmad-output/implementation-artifacts/story-11-1-test-email-operator')
records = []


def run(args, env):
    r = sp.run(args, env=env, capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=60)
    records.append(dict(args=args, exit=r.returncode, stdout=r.stdout, stderr=r.stderr)); return r


base = dict(os.environ, PACKCALL_ENVIRONMENT='test')
ENVFILE = ['--env-file', 'tests/acceptance/operators/acceptance.env']
TEST_COMPOSE = ['-f', 'docker-compose.yml', '-f', 'docker-compose.test.yml']

# Compose-level matrix: TEST_* live in the test overlay, preflight validates the merged config.
for mode, overlay, success in [('inprocess', False, True), ('http', True, True), ('http', False, False),
                               ('inprocess', True, False), (' ', False, False), ('unknown', True, False)]:
    env = dict(base, TEST_SENDER_MODE=mode, TEST_OPERATOR_URL='http://packcall.test-email-operator:8000')
    args = ['python', 'tests/acceptance/operators/preflight.py', *ENVFILE, '-p', 'packcall-b11-config', *TEST_COMPOSE]
    if overlay: args += ['-f', 'docker-compose.test-http.yml']
    assert (run(args, env).returncode == 0) == success, (mode, overlay)

# TEST_SIMULATE_ERRORS default reaches only Api/Worker; Migrator no longer receives TEST_*.
for value in [None, '', 'false', 'true']:
    env = dict(base, TEST_SENDER_MODE='inprocess')
    if value is None: env.pop('TEST_SIMULATE_ERRORS', None)
    else: env['TEST_SIMULATE_ERRORS'] = value
    r = run(['docker', 'compose', *ENVFILE, *TEST_COMPOSE, 'config', '--format', 'json'], env)
    assert r.returncode == 0
    services = json.loads(r.stdout)['services']
    flags = [str(services[host]['environment']['TEST_SIMULATE_ERRORS']).lower() for host in ['packcall.api', 'packcall.worker']]
    assert flags == [value if value in ('true', 'false') else 'false'] * 2
    assert 'TEST_SIMULATE_ERRORS' not in services['packcall.migrator']['environment']

# Host-level startup matrix on standalone images with --network none.
UNUSED_DB = 'Host=localhost;Database=unused;Username=unused;Password=unused'
for host in ['api', 'worker', 'migrator']:
    image = 'packcall' + host

    def docker_run(config, extra=()):
        args = ['docker', 'run', '--rm', '--network', 'none']
        for key, value in config.items(): args += ['-e', key + '=' + value]
        return run(args + [image, *extra], base)

    for value in [None, '', '   ', 'stage']:
        config = {'PACKCALL_ENVIRONMENT': 'test'}
        if value is None: config.pop('PACKCALL_ENVIRONMENT')
        else: config['PACKCALL_ENVIRONMENT'] = value
        r = docker_run(config)
        assert r.returncode == 1 and 'PACKCALL_ENVIRONMENT:' in r.stderr, (host, value, r.stderr)
    for mode in ['disabled', 'fake', 'live', 'bogus']:
        r = docker_run({'PACKCALL_ENVIRONMENT': 'test', 'TELEGRAM_SEND_MODE': mode})
        assert r.returncode == 1 and 'TELEGRAM_SEND_MODE' in r.stderr and 'PACKCALL_ENVIRONMENT=test|prod' in r.stderr, (host, mode)
    # prod passes the environment guard; a missing connection string still fails safely.
    r = docker_run({'PACKCALL_ENVIRONMENT': 'prod'})
    assert r.returncode == 1 and 'InvalidOperationException' in r.stderr, (host, r.stderr)
    if host != 'migrator':
        r = docker_run({'PACKCALL_ENVIRONMENT': 'prod', 'TEST_SENDER_MODE': 'inprocess', 'ConnectionStrings__Postgres': UNUSED_DB})
        assert r.returncode == 1 and 'TEST_SENDER_MODE' in r.stderr and 'email/EmailMockAgnostic' in r.stderr, (host, r.stderr)
        r = docker_run({'PACKCALL_ENVIRONMENT': 'prod', 'Operators__EmailMockAgnostic__Enabled': 'true', 'ConnectionStrings__Postgres': UNUSED_DB})
        assert r.returncode == 1 and 'email/EmailMockAgnostic' in r.stderr, (host, r.stderr)
    # CLI overrides the environment: a valid transitional mode reaches the connection guard, not a mode error.
    r = run(['docker', 'run', '--rm', '--network', 'none', '-e', 'PACKCALL_ENVIRONMENT=test',
             '-e', 'TEST_SENDER_MODE=unknown', image, '--TEST_SENDER_MODE=inprocess'], base)
    assert r.returncode == 1 and 'InvalidOperationException' in r.stderr and 'TEST_SENDER_MODE:' not in r.stderr, (host, r.stderr)
    for standard in ['Development', 'Production']:
        r = docker_run({'PACKCALL_ENVIRONMENT': 'test', 'TEST_SENDER_MODE': 'inprocess', 'ConnectionStrings__Postgres': '',
                        'DOTNET_ENVIRONMENT': standard, 'ASPNETCORE_ENVIRONMENT': standard})
        assert r.returncode == 1 and 'InvalidOperationException' in r.stderr, (host, standard)
(OUT / 'configuration-matrix.json').write_text(json.dumps(records, indent=2), encoding='utf-8'); print('Configuration matrix PASS')
