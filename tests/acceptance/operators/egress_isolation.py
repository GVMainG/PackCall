"""Egress isolation proof (E08-REQ-10/11, INV-3; решение 4Б ADR 0009).

Сеть тестового Compose-проекта internal: контрольный приёмник вне сети не получает запросов
от Worker, положительный контроль снаружи достижим, API доступен с хоста, эмуляторы принимают
сообщения, merged config test/prod разделён. Только свежие изолированные проекты; тома не удаляются.
"""
import datetime, json, os, pathlib, re, subprocess as sp, time, urllib.request, uuid

ROOT = pathlib.Path.cwd()
OUT = ROOT/'artifacts/acceptance/story-84-7-egress-isolation'
RUN = OUT/('run-'+datetime.datetime.now().strftime('%Y%m%d-%H%M%S'))
RUN.mkdir(parents=True)
project = 'packcall-egress-'+uuid.uuid4().hex[:6]
control_net = project+'-control'
receiver = project+'-receiver'
egress_worker = project+'-egress-worker'
ENVFILE = ['--env-file','tests/acceptance/operators/acceptance.env']
compose = ['docker','compose',*ENVFILE,'-p',project,'-f','docker-compose.test.yml',
           '-f','tests/acceptance/operators/compose.acceptance.yml']
env = dict(os.environ)
for key in ['PACKCALL_ENVIRONMENT','TEST_SENDER_MODE','TEST_SIMULATE_ERRORS','TEST_OPERATOR_URL','TEST_OPERATOR_TIMEOUT_SECONDS',
            'TELEGRAM_SEND_MODE','TELEGRAM_ENABLED','TELEGRAM_BOT_TOKEN','TELEGRAM_TEST_BOT_TOKEN','TELEGRAM_TEST_CHAT_ID','TELEGRAM_API_BASE_URL',
            'TELEGRAM_MOCK_PROFILE','DOCKER_REGISTRY','POSTGRES_DB','POSTGRES_USER','POSTGRES_PASSWORD',
            'PACKCALL_API_PORT','PACKCALL_UI_PORT']:
    env.pop(key, None)
# Параллельные изолированные стенды: случайные свободные loopback-порты у обоих проектов.
env['PACKCALL_API_PORT'] = '0'
env['PACKCALL_UI_PORT'] = '0'
SYNTHETIC_TOKEN = '123:synthetic-egress'
SYNTHETIC_TEST_TOKEN = '124:synthetic-test-live-egress'
SYNTHETIC_SMTP_PASSWORD = 'synthetic-smtp-password'
LOCAL = 'Operators__email__EmailMockAgnostic__'
HTTP = 'Operators__email__EmailMockAgnosticHttp__'
TELEGRAM = 'Operators__telegram__telegram-bot__'
TELEGRAM_LIVE = 'Operators__telegram__telegram-bot-live__'
results = {'project': project, 'status': 'running'}
(RUN/'results.json').write_text(json.dumps(results))

def cmd(args, run_env=None, check=True, timeout=180):
    try: r = sp.run(args, capture_output=True, text=True, encoding='utf-8', errors='replace', env=run_env or env, timeout=timeout)
    except sp.TimeoutExpired as e:
        with (RUN/'commands.jsonl').open('a', encoding='utf-8') as f: f.write(json.dumps({'args': args, 'timeout': timeout, 'stdout': str(e.stdout), 'stderr': str(e.stderr)})+'\n')
        raise
    safe_stdout = r.stdout.replace(SYNTHETIC_TOKEN,'<redacted>').replace(SYNTHETIC_TEST_TOKEN,'<redacted>').replace(SYNTHETIC_SMTP_PASSWORD,'<redacted>')
    safe_stderr = r.stderr.replace(SYNTHETIC_TOKEN,'<redacted>').replace(SYNTHETIC_TEST_TOKEN,'<redacted>').replace(SYNTHETIC_SMTP_PASSWORD,'<redacted>')
    with (RUN/'commands.jsonl').open('a', encoding='utf-8') as f: f.write(json.dumps({'args': args, 'exit': r.returncode, 'stdout': safe_stdout, 'stderr': safe_stderr})+'\n')
    if check and r.returncode: raise RuntimeError(str(args)+': '+r.stderr[-1000:]+r.stdout[-1000:])
    return r

def wait(fn, seconds=60):
    end = time.monotonic()+seconds
    while time.monotonic() < end:
        try:
            if fn(): return
        except Exception: pass
        time.sleep(.2)
    raise AssertionError('bounded wait expired')

def sql(query): return cmd(['docker','exec',project+'-packcall.db-1','psql','-U','packcall','-d','packcall','-Atc',query]).stdout.strip()

def api(path, body=None):
    port = cmd(['docker','port',project+'-packcall.api-1','8080/tcp']).stdout.strip().split(':')[-1]
    req = urllib.request.Request('http://127.0.0.1:'+port+'/api/'+path, data=None if body is None else json.dumps(body).encode(), headers={'Content-Type':'application/json'})
    with urllib.request.urlopen(req, timeout=5) as r: return json.load(r)

def receiver_count(): return cmd(['docker','logs',receiver]).stdout.count('egress-request')

def python_probe(network, target):
    return cmd(['docker','run','--rm','--network',network,'python:3.12.10-slim','python','-c',
                "import urllib.request; print(urllib.request.urlopen('"+target+"', timeout=3).status)"], check=False, timeout=45)

try:
    # E08-REQ-11: merged config — test internal, prod не internal, тома разделены, реальный Telegram только в prod.
    config = json.loads(cmd(compose+['config','--format','json']).stdout)
    assert config['networks']['default']['internal'] is True
    assert config['networks']['edge'].get('internal', False) is False
    assert set(config['services']['packcall.api']['networks']) == {'default', 'edge'}
    assert set(config['services']['packcall.ui']['networks']) == {'edge'}
    for name in ['packcall.worker','packcall.migrator','packcall.db','packcall.test-email-operator','packcall.test-telegram']:
        assert set(config['services'][name]['networks']) == {'default'}, (name, config['services'][name].get('networks'))
    for host in ['packcall.api','packcall.worker']:
        values = config['services'][host]['environment']
        assert values['PACKCALL_ENVIRONMENT'] == 'test'
        assert values[LOCAL+'Enabled'] == values[HTTP+'Enabled'] == values[TELEGRAM+'Enabled'] == 'true'
        assert values[HTTP+'Url'] == 'http://packcall.test-email-operator:8000'
        assert not any(key.startswith('TEST_') or key == 'TELEGRAM_SEND_MODE' for key in values)
        assert 'TELEGRAM_BOT_TOKEN' not in values
        assert values[TELEGRAM_LIVE+'Enabled'] == 'false' and 'TELEGRAM_TEST_BOT_TOKEN' not in values
    assert not any(key.startswith(('Operators__','TEST_','TELEGRAM_')) for key in config['services']['packcall.migrator']['environment'])
    prod_project = project+'-prod'
    prod_compose = ['docker','compose',*ENVFILE,'-p',prod_project,'-f','docker-compose.prod.yml']
    prod_env = dict(env, TELEGRAM_ENABLED='true', TELEGRAM_BOT_TOKEN=SYNTHETIC_TOKEN)
    prod_config = json.loads(cmd(prod_compose+['config','--format','json'], run_env=prod_env).stdout)
    assert prod_config['networks']['default'].get('internal', False) is False
    assert set(prod_config['networks']) == {'default'}
    assert 'packcall.test-email-operator' not in prod_config['services'] and 'packcall.test-telegram' not in prod_config['services']
    assert set(prod_config['services']['packcall.ui']['networks']) == {'default'}
    test_volume = config['volumes']['packcall-postgres-data']['name']
    prod_volume = prod_config['volumes']['packcall-postgres-data']['name']
    assert test_volume == project+'_packcall-postgres-data' and prod_volume == prod_project+'_packcall-postgres-data' and test_volume != prod_volume
    assert config['name'] == project and prod_config['name'] == prod_project and config['name'] != prod_config['name']
    assert 'TELEGRAM_BOT_TOKEN' in prod_config['services']['packcall.worker']['environment']
    assert 'TELEGRAM_BOT_TOKEN' not in prod_config['services']['packcall.api']['environment']
    assert 'TELEGRAM_BOT_TOKEN' not in prod_config['services']['packcall.migrator']['environment']
    for host in ['packcall.api','packcall.worker']:
        assert prod_config['services'][host]['environment'][TELEGRAM+'Enabled'] == 'true'
        assert 'TELEGRAM_TEST_CHAT_ID' not in prod_config['services'][host]['environment']
        assert 'TELEGRAM_TEST_BOT_TOKEN' not in prod_config['services'][host]['environment']
    for service in ['packcall.api','packcall.worker']:
        values = config['services'][service]['environment']
        assert 'TELEGRAM_BOT_TOKEN' not in values and values['TELEGRAM_API_BASE_URL'] == 'http://packcall.test-telegram:8000'
    live_compose = ['docker','compose',*ENVFILE,'-p',project+'-live','-f','docker-compose.test.yml',
                    '-f','docker-compose.test-live.yml']
    live_env = dict(env, TELEGRAM_TEST_BOT_TOKEN=SYNTHETIC_TEST_TOKEN,
                    TELEGRAM_SMTP_HOST='smtp.example.test', TELEGRAM_SMTP_FROM='registration@example.test',
                    TELEGRAM_SMTP_PASSWORD=SYNTHETIC_SMTP_PASSWORD)
    live_config = json.loads(cmd(live_compose+['config','--format','json'], run_env=live_env).stdout)
    for host in ['packcall.api','packcall.worker']:
        values = live_config['services'][host]['environment']
        assert values[TELEGRAM+'Enabled'] == values[TELEGRAM_LIVE+'Enabled'] == 'true'
        assert 'TELEGRAM_BOT_TOKEN' not in values
    assert live_config['services']['packcall.worker']['environment']['TELEGRAM_TEST_BOT_TOKEN'] == SYNTHETIC_TEST_TOKEN
    assert 'TELEGRAM_TEST_BOT_TOKEN' not in live_config['services']['packcall.api']['environment']
    assert 'TELEGRAM_TEST_BOT_TOKEN' not in live_config['services']['packcall.migrator']['environment']
    assert live_config['services']['packcall.worker']['environment']['TELEGRAM_SMTP_PASSWORD'] == SYNTHETIC_SMTP_PASSWORD
    for host in ['packcall.api','packcall.migrator']:
        assert not any(key.startswith('TELEGRAM_SMTP_') for key in live_config['services'][host]['environment'])
    assert set(live_config['services']['packcall.worker']['networks']) == {'default','edge'}
    assert live_config['networks']['default']['internal'] is True
    results['REQ11-merged-config'] = 'passed'

    # Контрольный приёмник на отдельной не-internal сети; положительный контроль доказывает достижимость снаружи.
    cmd(['docker','network','create',control_net])
    fixture = str(ROOT/'tests/acceptance/operators/fixtures/egress_receiver.py')
    cmd(['docker','run','-d','--name',receiver,'--network',control_net,'--network-alias','receiver',
         '-v',fixture+':/fixture.py:ro','python:3.12.10-slim','python','-u','/fixture.py'])
    wait(lambda: 'receiver-listening' in cmd(['docker','logs',receiver]).stdout)
    assert python_probe(control_net, 'http://receiver:8000/').returncode == 0
    baseline = receiver_count()
    assert baseline == 1
    results['INV3-positive-control'] = 'passed'

    # E08-REQ-10: штатный test — оба эмулятора, кампания, API с хоста, БД сервисам.
    # Harness самодостаточен: --build собирает api/worker/migrator/test-email-operator с локальными именами.
    cmd(compose+['up','-d','--build','--wait'], timeout=600)
    assert cmd(['docker','network','inspect','-f','{{.Internal}}',project+'_default']).stdout.strip() == 'true'
    for container, suffixes in [
            ('packcall.api-1', ['default','edge']), ('packcall.worker-1', ['default']),
            ('packcall.ui-1', ['edge']),
            ('packcall.test-email-operator-1', ['default']), ('packcall.test-telegram-1', ['default'])]:
        attached = set(json.loads(cmd(['docker','inspect','-f','{{json .NetworkSettings.Networks}}',
                                       project+'-'+container]).stdout).keys())
        assert attached == {project+'_'+suffix for suffix in suffixes}, (container, attached)
    wait(lambda: api('channels') == ['email','telegram'])
    assert sql('select 1') == '1' and sql('select environment from packcall_environment') == 'test'
    chat_id = 100000+uuid.uuid4().int % 800000
    contact = api('contacts', {'channels': [{'channel':'email','address':'egress-'+uuid.uuid4().hex[:8]+'@example.test'},
                                            {'channel':'telegram','address':str(chat_id)}]})
    campaign = api('campaigns', {'name':'Egress mixed','messageText':'egress-isolation-marker','selection':'contactIds',
                                 'contactIds':[contact['id']],'channels':['email','telegram'],
                                 'operators':[{'channel':'email','name':'EmailMockAgnosticHttp'},
                                              {'channel':'telegram','name':'telegram-bot'}]})
    api('campaigns/'+campaign['id']+'/start', {})
    wait(lambda: sql("select count(*) from deliveries where campaign_id='"+campaign['id']+"' and delivery_status=2") == '2')
    # Sent записывается только после успешного ответа эмулятора: email-operator 200, Telegram ok+message_id.
    # Закреплённые маршруты ведут к эмуляторам (TELEGRAM_API_BASE_URL проверен в merged config), подмены нет (INV-2).
    assert sql("select channel from deliveries where campaign_id='"+campaign['id']+"' and delivery_status=2 order by channel") == 'email\ntelegram'
    assert sql("select operator from deliveries where campaign_id='"+campaign['id']+"' and delivery_status=2 order by channel") == 'EmailMockAgnosticHttp\ntelegram-bot'
    results['REQ10-normal-test'] = 'passed'

    # E08-REQ-10: эмулятор остановлен, Worker наведён на приёмник вне тестовой сети — ноль запросов, ни одного Sent.
    cmd(compose+['stop','packcall.worker','packcall.test-email-operator'])
    receiver_ip = cmd(['docker','inspect','-f','{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}',receiver]).stdout.strip()
    cmd(['docker','run','-d','--name',egress_worker,'--network',project+'_default',
         '-e','PACKCALL_ENVIRONMENT=test','-e',HTTP+'Enabled=true','-e',HTTP+'Url=http://'+receiver_ip+':8000',
         '-e',HTTP+'SimulateErrors=false','-e',HTTP+'TimeoutSeconds=5',
         '-e','ConnectionStrings__Postgres=Host=packcall.db;Database=packcall;Username=packcall;Password=packcall','packcallworker'])
    blocked = api('campaigns', {'name':'Egress blocked','messageText':'egress-isolation-marker','selection':'all','channels':['email'],
                                'operators':[{'channel':'email','name':'EmailMockAgnosticHttp'}]})
    api('campaigns/'+blocked['id']+'/start', {})
    def attempted():
        logs = cmd(['docker','logs',egress_worker])
        text = logs.stdout+logs.stderr
        # Любая попытка оператора (наследники TestOperatorException): при регрессии изоляции приёмник
        # ответит 200 и Classify бросит TestOperatorProtocolException — индикаторы ниже должны сработать, а не таймаут.
        return re.search(r'TestOperator\w*Exception', text) is not None
    wait(attempted)  # Worker действительно пытался отправить, а не простаивал
    time.sleep(3)
    assert receiver_count() == baseline  # ноль запросов из тестовой сети
    assert sql("select count(*) from deliveries where campaign_id='"+blocked['id']+"' and delivery_status=2") == '0'
    assert int(sql("select count(*) from delivery_status_journal where campaign_id='"+blocked['id']+"' and new_status=1")) >= 1
    # Прямая проба из internal-сети не достигает приёмника, а снаружи он по-прежнему жив.
    assert python_probe(project+'_default', 'http://'+receiver_ip+':8000/').returncode != 0
    assert python_probe(control_net, 'http://receiver:8000/').returncode == 0
    assert receiver_count() == baseline+1
    results['REQ10-egress-blocked'] = 'passed'
    results['status'] = 'passed'
except BaseException as error:
    results['status'] = 'failed'
    results['error'] = repr(error)
    raise
finally:
    logs = cmd(compose+['logs','--no-color'], check=False)
    (RUN/'compose.log').write_text(logs.stdout, encoding='utf-8')
    cmd(['docker','rm','-f',egress_worker], check=False)
    # down без -v: сети default/edge и контейнеры удаляются, тома сохраняются (пул подсетей не копится).
    cmd(compose+['down'], check=False)
    cmd(['docker','rm','-f',receiver], check=False)
    cmd(['docker','network','rm',control_net], check=False)
    (RUN/'results.json').write_text(json.dumps(results, indent=2))
print(json.dumps(results, indent=2))
