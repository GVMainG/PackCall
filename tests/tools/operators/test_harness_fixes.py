"""Focused harness checks; Docker and verification gates are mocked."""
import copy, json, os, pathlib, runpy, subprocess, tempfile, unittest
from unittest.mock import patch

ROOT=pathlib.Path(__file__).resolve().parents[3]
PREFLIGHT=ROOT/'tests/acceptance/operators/preflight.py'
MAIN=ROOT/'tests/acceptance/operators/run.py'
VERIFY=ROOT/'tests/acceptance/workers/coordination/verify.py'

class HarnessFixes(unittest.TestCase):
    def test_preflight_applicable_configuration(self):
        validate=runpy.run_path(str(PREFLIGHT))['validate']
        values=dict(PACKCALL_ENVIRONMENT='test',
                    Operators__email__EmailMockAgnostic__Enabled='true',
                    Operators__email__EmailMockAgnostic__SimulateErrors='false',
                    Operators__email__EmailMockAgnosticHttp__Enabled='true',
                    Operators__email__EmailMockAgnosticHttp__SimulateErrors='false',
                    Operators__email__EmailMockAgnosticHttp__Url='http://packcall.test-email-operator:8000',
                    Operators__email__EmailMockAgnosticHttp__TimeoutSeconds='5')
        services={name:dict(environment=copy.deepcopy(values)) for name in ['packcall.api','packcall.worker']}
        services['packcall.migrator']=dict(environment=dict(PACKCALL_ENVIRONMENT='test'))
        services['packcall.api'].update(ports=[{'host_ip':'127.0.0.1','target':8080}],networks={'default':None,'edge':None})
        services['packcall.worker'].update(networks={'default':None},depends_on={'packcall.test-email-operator':{'condition':'service_healthy'}})
        services['packcall.test-email-operator']={'networks':{'default':None}}
        networks={'default':{'internal':True},'edge':{'internal':False}}
        validate(services,networks)
        for key,value in [('Operators__email__EmailMockAgnostic__SimulateErrors','garbage'),('Operators__email__EmailMockAgnosticHttp__Url',''),('Operators__email__EmailMockAgnosticHttp__Url','http://user:secret@operator'),('Operators__email__EmailMockAgnosticHttp__TimeoutSeconds',''),('Operators__email__EmailMockAgnosticHttp__TimeoutSeconds','NaN'),('Operators__email__EmailMockAgnosticHttp__TimeoutSeconds','0'),('Operators__email__EmailMockAgnosticHttp__TimeoutSeconds','31')]:
            candidate=copy.deepcopy(services)
            for name in ['packcall.api','packcall.worker']:candidate[name]['environment'][key]=value
            with self.assertRaises(ValueError):validate(candidate,networks)
        candidate=copy.deepcopy(services);candidate['packcall.worker']['environment']['Operators__email__EmailMockAgnosticHttp__TimeoutSeconds']='6'
        with self.assertRaises(ValueError):validate(candidate,networks)
        for name in ['packcall.api','packcall.worker']:services[name]['environment']['Operators__email__EmailMockAgnosticHttp__TimeoutSeconds']='0.000000001'
        validate(services,networks)
        candidate=copy.deepcopy(services);candidate['packcall.worker']['environment']['TELEGRAM_SEND_MODE']='live'
        with self.assertRaises(ValueError):validate(candidate,networks)
        candidate=copy.deepcopy(services);candidate['packcall.api']['environment']['TELEGRAM_BOT_TOKEN']='123:marker'
        with self.assertRaises(ValueError):validate(candidate,networks)
        candidate=copy.deepcopy(services);candidate['packcall.migrator']['environment']['TEST_SENDER_MODE']='http'
        with self.assertRaises(ValueError):validate(candidate,networks)

    def test_preflight_prod_configuration(self):
        validate=runpy.run_path(str(PREFLIGHT))['validate']
        prod={'PACKCALL_ENVIRONMENT':'prod','Operators__telegram__telegram-bot__Enabled':'true','TELEGRAM_TEST_CHAT_ID':'12345'}
        services={'packcall.api':dict(environment=dict(prod),ports=[{'host_ip':'127.0.0.1','target':8080}]),
                  'packcall.worker':dict(environment=dict(prod,TELEGRAM_BOT_TOKEN='123:marker')),
                  'packcall.migrator':dict(environment=dict(PACKCALL_ENVIRONMENT='prod'))}
        validate(services)
        candidate=copy.deepcopy(services);candidate['packcall.api']['environment']['TELEGRAM_BOT_TOKEN']='123:marker'
        with self.assertRaises(ValueError):validate(candidate)
        candidate=copy.deepcopy(services);candidate['packcall.worker']['environment']['TEST_SENDER_MODE']='inprocess'
        with self.assertRaises(ValueError):validate(candidate)
        candidate=copy.deepcopy(services);candidate['packcall.migrator']['environment']['PACKCALL_ENVIRONMENT']='test'
        with self.assertRaises(ValueError):validate(candidate)
        candidate=copy.deepcopy(services);candidate['packcall.worker']['environment']['Operators__telegram__telegram-bot__Enabled']='false'
        with self.assertRaises(ValueError):validate(candidate)

    def test_failed_attempt_replaces_latest_and_persists_error(self):
        with tempfile.TemporaryDirectory() as directory, patch('subprocess.run',return_value=subprocess.CompletedProcess([],1,'','controlled failure')):
            previous=os.getcwd();os.chdir(directory)
            try:
                with self.assertRaises(AssertionError):runpy.run_path(str(MAIN))
                out=pathlib.Path(directory)/'_bmad-output/implementation-artifacts/story-11-1-test-email-operator'
                latest=pathlib.Path((out/'latest-run.txt').read_text())
                result=json.loads((latest/'results.json').read_text())
                self.assertEqual('failed',result['status']);self.assertIn('error',result)
            finally:os.chdir(previous)

    def test_retention_rejects_failed_run_and_stderr_payload(self):
        retention=MAIN.with_name('retention.py')
        for passed in [False,True]:
            with tempfile.TemporaryDirectory() as directory:
                previous=os.getcwd();os.chdir(directory)
                try:
                    out=pathlib.Path('_bmad-output/implementation-artifacts/story-11-1-test-email-operator');run=out/'saved';run.mkdir(parents=True)
                    (out/'latest-run.txt').write_text(str(run.resolve()))
                    (run/'results.json').write_text(json.dumps({'status':'passed' if passed else 'failed'}))
                    (run/'commands.jsonl').write_text(json.dumps({'args':['docker','compose','-p','packcall-b11-local-http-test']}))
                    def process(args,**kwargs):
                        if args[1]=='inspect':stdout=json.dumps([{'State':{'Health':{'Status':'healthy'}}}])
                        else:stdout=''
                        return subprocess.CompletedProcess(args,0,stdout,'privacy-stderr-marker' if args[1]=='logs' else '')
                    with patch('subprocess.run',side_effect=process) as mocked:
                        with self.assertRaises(AssertionError if passed else SystemExit):runpy.run_path(str(retention))
                        if not passed:mocked.assert_not_called()
                    if passed:self.assertEqual('privacy-stderr-marker',json.loads((out/'retention-logs.json').read_text())['stderr'])
                finally:os.chdir(previous)

    def test_verify_restores_only_saved_db_state_on_gate_failure(self):
        for running in [False,True]:
            with self.subTest(running=running), tempfile.TemporaryDirectory() as directory:
                out=pathlib.Path(directory);run=out/'saved';run.mkdir();(out/'latest-run.txt').write_text(str(run))
                (run/'results.json').write_text(json.dumps(dict(status='passed',project='saved-project',scenarios={f'W22-{i:02d}':'passed' for i in range(1,6)})))
                calls=[]
                def process(args,**kwargs):
                    calls.append(args)
                    if args[:2]==['docker','inspect']:body=json.dumps([{'State':{'Running':running}}])
                    elif args[:2]==['docker','port']:body='127.0.0.1:15432'
                    else:body=''
                    if args[:2]==['docker','run']:
                        reports=run/'test-results';reports.mkdir(exist_ok=True)
                        (reports/'regression.trx').write_text('<TestRun><ResultSummary><Counters total="1" passed="1" failed="0" notExecuted="0"/></ResultSummary></TestRun>')
                    return subprocess.CompletedProcess(args,1 if args[0]=='dotnet' else 0,body,'')
                with patch.dict(os.environ,W22_OUTPUT=str(out)),patch('subprocess.run',side_effect=process):
                    with self.assertRaises(AssertionError):runpy.run_path(str(VERIFY))
                lifecycle=[x for x in calls if x[:2] in (['docker','start'],['docker','stop'])]
                self.assertEqual([] if running else [['docker','start','saved-project-db-1'],['docker','stop','saved-project-db-1']],lifecycle)

if __name__=='__main__':unittest.main()
