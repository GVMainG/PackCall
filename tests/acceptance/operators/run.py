"""Bounded acceptance; fresh isolated projects only. Never removes volumes."""
import xml.etree.ElementTree as ET
import os, subprocess as sp, json, uuid, time, urllib.request, pathlib, datetime
ROOT=pathlib.Path.cwd()
OUT=ROOT/'_bmad-output/implementation-artifacts/story-11-1-test-email-operator'
RUN=OUT/('run-'+datetime.datetime.now().strftime('%Y%m%d-%H%M%S'))
RUN.mkdir(parents=True)
ENV=dict(os.environ,PACKCALL_ENVIRONMENT='test')
for key in ['TEST_SENDER_MODE','TEST_SIMULATE_ERRORS','TEST_OPERATOR_URL','TEST_OPERATOR_TIMEOUT_SECONDS',
            'TELEGRAM_SEND_MODE','TELEGRAM_BOT_TOKEN','TELEGRAM_TEST_CHAT_ID','TELEGRAM_API_BASE_URL',
            'TELEGRAM_MOCK_PROFILE','DOCKER_REGISTRY','POSTGRES_DB','POSTGRES_USER','POSTGRES_PASSWORD']:
    ENV.pop(key,None)
LOCAL='Operators__email__EmailMockAgnostic__'
HTTP='Operators__email__EmailMockAgnosticHttp__'
TELEGRAM='Operators__telegram__telegram-bot__'
results={"status":"running"}
(RUN/"results.json").write_text(json.dumps(results))
(OUT/"latest-run.txt").write_text(str(RUN))

def cmd(args, env=None, check=True, timeout=180):
    try:r=sp.run(args,capture_output=True,text=True,encoding='utf-8',errors='replace',env=env or ENV,timeout=timeout)
    except sp.TimeoutExpired as e:
        with (RUN/'commands.jsonl').open('a') as f:f.write(json.dumps({'args':args,'timeout':timeout,'stdout':str(e.stdout),'stderr':str(e.stderr)})+'\n')
        raise
    with (RUN/'commands.jsonl').open('a',encoding='utf-8') as f:f.write(json.dumps({'args':args,'exit':r.returncode,'stdout':r.stdout,'stderr':r.stderr})+'\n')
    if check and r.returncode:raise RuntimeError(str(args)+': '+r.stderr[-1000:]+r.stdout[-1000:])
    return r

def wait(fn, seconds=35):
    end=time.monotonic()+seconds
    while time.monotonic()<end:
        try:
            value=fn()
            if value:return value
        except Exception:pass
        time.sleep(.1)
    raise AssertionError('bounded wait expired')

def canonical_worker_env(http):
    args=['-e','PACKCALL_ENVIRONMENT=test',
          '-e',LOCAL+'Enabled=true','-e',LOCAL+'SimulateErrors=false']
    if http:
        args+=['-e',HTTP+'Enabled=true','-e',HTTP+'SimulateErrors=false',
               '-e',HTTP+'Url=http://packcall.test-email-operator:8000','-e',HTTP+'TimeoutSeconds=5']
    return args

try:
    # Neutral env file: negative interpolation checks must not fall back to a working .env.
    base=['docker','compose','--env-file','tests/acceptance/operators/acceptance.env','-f','docker-compose.yml']
    test_compose=base+['-f','docker-compose.test.yml']
    # Only PACKCALL_ENVIRONMENT remains required by the base/test interpolation.
    for value in [None,'']:
        env=dict(ENV)
        if value is None:env.pop('PACKCALL_ENVIRONMENT',None)
        else:env['PACKCALL_ENVIRONMENT']=value
        r=cmd(base+['-f','docker-compose.test.yml','config'],env,check=False)
        assert r.returncode!=0 and 'PACKCALL_ENVIRONMENT' in r.stderr
    results['CFG11-05']='passed'
    # Build actual published host images plus external operator.
    cmd(test_compose+['-f','docker-compose.test-http.yml','-p','packcall-b11-build','build'],timeout=600)
    for host in ['Api','Worker','Migrator']:
        cmd(['dotnet','publish','src/PackCall.'+host,'-c','Release','-o',str(OUT/'publish'/host)],timeout=180)
    # Standalone images: bad config cannot touch an unavailable DB or contact an operator.
    for host in ['api','worker','migrator']:
        image='packcall'+host
        cases=[]
        for value in [None,'','   ','stage']:
            config={'PACKCALL_ENVIRONMENT':'test'}
            if value is None:config.pop('PACKCALL_ENVIRONMENT')
            else:config['PACKCALL_ENVIRONMENT']=value
            cases.append((config,'PACKCALL_ENVIRONMENT:'))
        for mode in ['disabled','fake','live','bogus']:
            cases.append(({'PACKCALL_ENVIRONMENT':'test','TELEGRAM_SEND_MODE':mode},'PACKCALL_ENVIRONMENT=test|prod'))
        # prod passes the environment guard; without a connection string it still fails safely.
        cases.append(({'PACKCALL_ENVIRONMENT':'prod'},'InvalidOperationException'))
        if host!='migrator':
            cases.append(({'PACKCALL_ENVIRONMENT':'test',HTTP+'Enabled':'true',
                           HTTP+'Url':'http://user:marker@localhost/?query=marker',HTTP+'TimeoutSeconds':'5',
                           HTTP+'SimulateErrors':'false',
                           'ConnectionStrings__Postgres':'Host=localhost;Database=unused;Username=unused;Password=unused'},
                          'Operators:email:EmailMockAgnosticHttp:Url'))
        for config, expected in cases:
            args=['docker','run','--rm','--network','none','-w','/tmp','--entrypoint','dotnet']
            for key,value in config.items():args+=['-e',key+'='+value]
            r=cmd(args+[image,'/app/PackCall.'+host.title()+'.dll'],check=False,timeout=30)
            assert r.returncode==1 and expected in r.stderr and 'marker' not in r.stderr,(host,config,r.stderr)
    results['CFG11-02-prod-unavailable']='passed'

    for mode,use_http,operator_name in [('local',False,'EmailMockAgnostic'),
                                        ('local-http',True,'EmailMockAgnosticHttp')]:
        project='packcall-b11-'+mode+'-'+uuid.uuid4().hex[:6]
        env=dict(ENV)
        compose=test_compose+['-p',project]
        if use_http:
            compose+=['-f','docker-compose.test-http.yml']
        compose+=['-f','tests/acceptance/operators/compose.acceptance.yml']
        def dc(*args):return cmd(compose+list(args),env)
        def sql(query,database='packcall'):return cmd(['docker','exec',project+'-packcall.db-1','psql','-U','packcall','-d',database,'-Atc',query]).stdout.strip()
        def api(path, body=None):
            port=cmd(['docker','port',project+'-packcall.api-1','8080/tcp']).stdout.strip().split(':')[-1]
            req=urllib.request.Request('http://127.0.0.1:'+port+'/api/'+path,data=None if body is None else json.dumps(body).encode(),headers={'Content-Type':'application/json'})
            with urllib.request.urlopen(req,timeout=5) as r:return json.load(r)
        def run_host(host,environment,database='packcall',extra=(),name=None):
            args=['docker','run','--network',project+'_default','-e','PACKCALL_ENVIRONMENT='+environment,
                  '-e','ConnectionStrings__Postgres=Host=packcall.db;Database='+database+';Username=packcall;Password=packcall']
            if host=='worker' and environment=='test':
                # Регистрация модуля предшествует гейту: срез Email должен быть валидным.
                args+=canonical_worker_env(use_http)
            if name:args+=['--name',name]
            else:args+=['--rm']
            return cmd(args+['packcall'+host]+list(extra),env,check=False,timeout=90)
        def start_explicit(name, selected_operator):
            campaign=api('campaigns',{'name':name,'messageText':'synthetic-marker',
                                      'selection':'all','channels':['email'],
                                      'operators':[{'channel':'email','name':selected_operator}]})
            api('campaigns/'+campaign['id']+'/start',{})
            return campaign['id']
        try:
            config=json.loads(dc('config','--format','json').stdout)
            for service in ['packcall.api','packcall.worker']:
                actual=config['services'][service]['environment']
                assert actual['PACKCALL_ENVIRONMENT']=='test'
                assert actual[LOCAL+'Enabled']=='true' and actual[LOCAL+'SimulateErrors']=='false'
                assert 'TEST_SENDER_MODE' not in actual and not any(key.startswith('TEST_') for key in actual)
                assert not any(key.startswith(TELEGRAM) or key.startswith('TELEGRAM_') for key in actual)
                if use_http:
                    assert actual[HTTP+'Enabled']=='true' and actual[HTTP+'SimulateErrors']=='false'
                    assert actual[HTTP+'Url']=='http://packcall.test-email-operator:8000'
                    assert actual[HTTP+'TimeoutSeconds']=='5'
                else:
                    assert not any(key.startswith(HTTP) for key in actual)
            migrator_env=config['services']['packcall.migrator']['environment']
            assert migrator_env['PACKCALL_ENVIRONMENT']=='test'
            assert not any(key.startswith(('Operators__','TEST_','TELEGRAM_')) for key in migrator_env)
            if use_http:
                assert config['services']['packcall.worker']['depends_on']['packcall.test-email-operator']['condition']=='service_healthy'
                assert 'packcall.test-email-operator' in config['services']
            else:
                assert 'packcall.test-email-operator' not in config['services']
            dc('up','-d','packcall.db')
            wait(lambda:sql("select count(*) from information_schema.tables where table_schema='public'")=='0')
            # prod is a valid environment now: the worker waits at the read-only gate and applies no DDL.
            empty_worker=project+'-prod-empty-worker'
            cmd(['docker','run','-d','--name',empty_worker,'--network',project+'_default',
                 '-e','PACKCALL_ENVIRONMENT=prod','-e','ConnectionStrings__Postgres=Host=packcall.db;Database=packcall;Username=packcall;Password=packcall','packcallworker'],env)
            time.sleep(4)
            assert json.loads(cmd(['docker','inspect',empty_worker]).stdout)[0]['State']['Running']
            assert sql("select count(*) from information_schema.tables where table_schema='public'")=='0'
            cmd(['docker','rm','-f',empty_worker])
            dc('up','-d','--no-build')
            wait(lambda:api('campaigns') is not None)
            # Fresh database: Migrator applied migrations and bound the environment marker automatically.
            assert sql('select environment from packcall_environment')=='test'
            # Real API creates the entire delivery snapshot; no direct fixture SQL for happy path.
            for i in range(3):api('recipients',{'email':f'b11-{i}@example.test'})
            if use_http:
                # Both Email modules are enabled; each explicit campaign uses its own pinned operator.
                local_campaign=start_explicit('B11 local Email','EmailMockAgnostic')
                wait(lambda:sql("select count(*) from deliveries where campaign_id='"+local_campaign+"' and delivery_status=2 and operator='EmailMockAgnostic'")=='3')
                wait(lambda:sql("select count(*) from delivery_status_journal j join deliveries d on d.id=j.delivery_id where d.campaign_id='"+local_campaign+"' and j.new_status=2")=='3')
                assert sql("select status from campaigns where id='"+local_campaign+"'")=='2'
                http_campaign=start_explicit('B11 HTTP Email','EmailMockAgnosticHttp')
                wait(lambda:sql("select count(*) from deliveries where campaign_id='"+http_campaign+"' and delivery_status=2 and operator='EmailMockAgnosticHttp'")=='3')
                wait(lambda:sql("select count(*) from delivery_status_journal j join deliveries d on d.id=j.delivery_id where d.campaign_id='"+http_campaign+"' and j.new_status=2")=='3')
                assert sql("select status from campaigns where id='"+http_campaign+"'")=='2'
                assert sql("select string_agg(distinct operator, ',' order by operator) from deliveries where delivery_status=2")=='EmailMockAgnostic,EmailMockAgnosticHttp'
            else:
                campaign=start_explicit('B11 smoke','EmailMockAgnostic')
                wait(lambda:sql("select count(*) from deliveries where campaign_id='"+campaign+"' and delivery_status=2 and operator='EmailMockAgnostic'")=='3')
                wait(lambda:sql("select count(*) from delivery_status_journal where new_status=2")=='3')
                assert sql("select status from campaigns where id='"+campaign+"'")=='2'
                assert sql("select operator from deliveries limit 1")=='EmailMockAgnostic'
            snapshot=sql("select json_build_object('deliveries',(select json_agg(d) from deliveries d),'journal',(select json_agg(j) from delivery_status_journal j),'campaigns',(select json_agg(c) from campaigns c))")
            (RUN/(mode+'-terminal.json')).write_text(snapshot)
            if not use_http:
                reports=RUN/'results';reports.mkdir()
                sdk_container=project+'-sdk-tests'
                try:
                    # internal default даёт доступ к БД; bridge подключается до старта ради внешнего NuGet restore (ADR 0009, 4Б).
                    cmd(['docker','create','--name',sdk_container,'--network',project+'_default','-w','/work',
                         '-e','PACKCALL_TEST_POSTGRES=Host=packcall.db;Database=packcall;Username=packcall;Password=packcall;Pooling=false',
                         '-e','PACKCALL_ENVIRONMENT=test','-e','TEST_SENDER_MODE=inprocess',
                         '--mount',f'type=bind,source={ROOT},target=/source,readonly',
                         '--mount',f'type=bind,source={reports},target=/results',
                         'mcr.microsoft.com/dotnet/sdk:10.0','sh','-ec',
                         "tar -C /source --exclude=bin --exclude=obj -cf /tmp/source.tar config src tests; "
                         "tar -xf /tmp/source.tar; "
                         "dotnet test tests/PackCall.Test --logger 'trx;LogFileName=full.trx' --results-directory /results"],
                        timeout=600)  # create тянет SDK-образ при отсутствии; бюджет pull как у start -a
                    cmd(['docker','network','connect','bridge',sdk_container])
                    cmd(['docker','start','-a',sdk_container],timeout=600)
                finally:
                    cmd(['docker','rm','-f',sdk_container],check=False)
                counters=ET.parse(RUN/'results/full.trx').find('.//{*}Counters').attrib
                assert int(counters['total'])>0 and counters['passed']==counters['total'] and int(counters.get('failed',0))==0 and int(counters.get('notExecuted',0))==0,counters
                (RUN/'test-counters.json').write_text(json.dumps(counters,indent=2))
            else:
                operator=project+'-packcall.test-email-operator-1'
                assert json.loads(cmd(['docker','inspect',operator]).stdout)[0]['Mounts']==[]
                before=cmd(['docker','diff',operator]).stdout
                probe="import json,urllib.request; p=dict(delivery_id='11111111-1111-1111-1111-111111111111',campaign_id='22222222-2222-2222-2222-222222222222',recipient_id='33333333-3333-3333-3333-333333333333',recipient_email='marker@example.test',message_text='privacy-marker',simulate_errors=False); [urllib.request.urlopen(urllib.request.Request('http://localhost:8000/v1/email/send',data=json.dumps(p).encode(),headers={'Content-Type':'application/json'})).read() for _ in range(5)]"
                cmd(['docker','exec',operator,'python','-c',probe])
                assert cmd(['docker','diff',operator]).stdout==before
                cmd(['docker','restart',operator])
                wait(lambda:json.loads(cmd(['docker','inspect',operator]).stdout)[0]['State']['Health']['Status']=='healthy')
                assert cmd(['docker','diff',operator]).stdout==before
                logs=cmd(['docker','logs',operator])
                (RUN/'operator-logs.json').write_text(json.dumps(dict(stdout=logs.stdout,stderr=logs.stderr)))
                assert logs.stdout.strip()=='' and logs.stderr.strip()==''
                # Only the HTTP Email URL changes; the local Email and explicit routing stay pinned.
                alternate=project+'-alternate'
                fixture=str(ROOT/'tests/acceptance/operators/fixtures/alternate.py')
                cmd(['docker','run','-d','--name',alternate,'--network',project+'_default','--network-alias','alternate','-v',fixture+':/fixture.py:ro','python:3.12.10-slim','python','-u','/fixture.py'])
                dc('stop','packcall.worker','packcall.test-email-operator')
                changed=project+'-changed-worker'
                try:
                    cmd(compose+['run','-d','--no-deps','--name',changed,
                                 '-e',HTTP+'Url=http://alternate:8000','packcall.worker'],env)
                    changed_local=start_explicit('Changed worker local','EmailMockAgnostic')
                    wait(lambda:sql("select count(*) from deliveries where campaign_id='"+changed_local+"' and delivery_status=2 and operator='EmailMockAgnostic'")=='3')
                    # The local in-process Email never calls the HTTP fixture.
                    assert cmd(['docker','logs',alternate]).stdout.count('fixture-called')==0
                    changed_http=start_explicit('Changed worker HTTP','EmailMockAgnosticHttp')
                    wait(lambda:sql("select count(*) from deliveries where campaign_id='"+changed_http+"' and delivery_status=2 and operator='EmailMockAgnosticHttp'")=='3')
                    assert cmd(['docker','logs',alternate]).stdout.count('fixture-called')==3
                finally:
                    cmd(['docker','stop',changed,alternate],check=False)
            # E08-REQ-13: a host of another environment is stopped before the first record change.
            terminal_count='3' if not use_http else '12'
            for host in ['api','worker','migrator']:
                r=run_host(host,'prod')
                assert r.returncode==1 and 'test' in r.stderr and 'prod' in r.stderr,(host,r.stderr)
            assert sql('select count(*) from deliveries where delivery_status=2')==terminal_count
            # Existing database without a marker: refusal until explicit confirmation, then binding.
            sql('CREATE DATABASE legacy83')
            r=run_host('migrator','test','legacy83');assert r.returncode==0,r.stderr
            sql('DELETE FROM packcall_environment','legacy83')
            history_before=sql('select count(*) from "__EFMigrationsHistory"','legacy83')
            r=run_host('migrator','test','legacy83')
            assert r.returncode==1 and '--confirm-environment=test' in r.stderr,r.stderr
            assert sql('select count(*) from "__EFMigrationsHistory"','legacy83')==history_before
            r=run_host('worker','test','legacy83')
            assert r.returncode==1 and '--confirm-environment=test' in r.stderr,r.stderr
            r=run_host('migrator','test','legacy83',extra=('--confirm-environment=prod',))
            assert r.returncode==1 and '--confirm-environment=test' in r.stderr,r.stderr
            r=run_host('migrator','test','legacy83',extra=('--confirm-environment=test',))
            assert r.returncode==0,r.stderr
            assert sql('select environment from packcall_environment','legacy83')=='test'
            # Mismatch is refused always, even with a matching confirmation flag.
            r=run_host('migrator','prod','legacy83',extra=('--confirm-environment=prod',))
            assert r.returncode==1 and 'test' in r.stderr and 'prod' in r.stderr,r.stderr
            assert sql('select environment from packcall_environment','legacy83')=='test'
            # After confirmation the test worker passes the gate on the formerly unmarked database.
            confirmed=project+'-confirmed-worker'
            args=['docker','run','-d','--name',confirmed,'--network',project+'_default']
            args+=canonical_worker_env(use_http)
            args+=['-e','ConnectionStrings__Postgres=Host=packcall.db;Database=legacy83;Username=packcall;Password=packcall','packcallworker']
            cmd(args,env)
            # Readiness of this test worker includes the hosted gate and DeliveryWorker start after SchemaGate.
            wait(lambda:(lambda out:'Schema ready' in out and 'Parallelism=' in out)(cmd(['docker','logs',confirmed]).stdout),30)
            cmd(['docker','rm','-f',confirmed])
            results[mode]='passed'
        finally:
            (RUN/(mode+'-compose.log')).write_text(dc('logs','--no-color').stdout,encoding='utf-8')
            dc('stop')
    results['status']='passed'
except BaseException as error:
    results['status']='failed'
    results['error']=repr(error)
    raise
finally:
    (RUN/'results.json').write_text(json.dumps(results,indent=2))
    (OUT/'latest-run.txt').write_text(str(RUN))
print(json.dumps(results,indent=2))
