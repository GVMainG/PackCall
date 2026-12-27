"""Offline matrix for canonical Compose preflight and Visual Studio compose project."""
import copy
import pathlib
import runpy
import unittest
import xml.etree.ElementTree as ET

ROOT = pathlib.Path(__file__).resolve().parents[3]
PREFLIGHT = runpy.run_path(str(ROOT / 'tests/acceptance/operators/preflight.py'))
validate = PREFLIGHT['validate']
EMAIL_LOCAL = 'Operators__email__EmailMockAgnostic__'
EMAIL_HTTP = 'Operators__email__EmailMockAgnosticHttp__'
TELEGRAM = 'Operators__telegram__telegram-bot__'


def test_profile(*, http=False, telegram=False):
    local = {
        'PACKCALL_ENVIRONMENT': 'test',
        EMAIL_LOCAL + 'Enabled': 'true',
        EMAIL_LOCAL + 'SimulateErrors': 'false',
    }
    services = {
        'packcall.api': {'environment': dict(local), 'networks': {'default': None, 'edge': None}},
        'packcall.worker': {'environment': dict(local), 'networks': {'default': None}},
        'packcall.migrator': {'environment': {'PACKCALL_ENVIRONMENT': 'test'}, 'networks': {'default': None}},
    }
    networks = {'default': {'internal': True}, 'edge': {'internal': False}}
    if http:
        http_values = {
            EMAIL_HTTP + 'Enabled': 'true',
            EMAIL_HTTP + 'SimulateErrors': 'false',
            EMAIL_HTTP + 'Url': 'http://packcall.test-email-operator:8000',
            EMAIL_HTTP + 'TimeoutSeconds': '5',
        }
        for host in ('packcall.api', 'packcall.worker'):
            services[host]['environment'].update(http_values)
        services['packcall.test-email-operator'] = {'networks': {'default': None}}
        services['packcall.worker'].setdefault('depends_on', {})['packcall.test-email-operator'] = {
            'condition': 'service_healthy'}
    if telegram:
        for host in ('packcall.api', 'packcall.worker'):
            services[host]['environment'].update({
                TELEGRAM + 'Enabled': 'true',
                'TELEGRAM_API_BASE_URL': 'http://packcall.test-telegram:8000',
            })
        services['packcall.api']['ports'] = [{'host_ip': '127.0.0.1', 'target': 8080, 'protocol': 'tcp'}]
        services['packcall.test-telegram'] = {'networks': {'default': None}}
        services['packcall.worker'].setdefault('depends_on', {})['packcall.test-telegram'] = {
            'condition': 'service_healthy'}
    return services, networks


def prod_profile(*, enabled=False):
    services = {
        'packcall.api': {'environment': {'PACKCALL_ENVIRONMENT': 'prod'}, 'networks': {'default': None},
                         'ports': [{'host_ip': '127.0.0.1', 'target': 8080, 'protocol': 'tcp'}]},
        'packcall.worker': {'environment': {'PACKCALL_ENVIRONMENT': 'prod'}, 'networks': {'default': None}},
        'packcall.migrator': {'environment': {'PACKCALL_ENVIRONMENT': 'prod'}, 'networks': {'default': None}},
    }
    if enabled:
        for host in ('packcall.api', 'packcall.worker'):
            services[host]['environment'][TELEGRAM + 'Enabled'] = 'true'
            services[host]['environment']['TELEGRAM_TEST_CHAT_ID'] = '12345'
        services['packcall.worker']['environment']['TELEGRAM_BOT_TOKEN'] = '123:synthetic-token'
    return services, {'default': {'internal': False}}


class PreflightTestMatrix(unittest.TestCase):
    def assert_rejected(self, services, networks):
        with self.assertRaises(ValueError):
            validate(services, networks)

    def test_local_test_profile_and_invalid_booleans(self):
        services, networks = test_profile()
        validate(services, networks)
        for host in ('packcall.api', 'packcall.worker'):
            for key, value in ((EMAIL_LOCAL + 'Enabled', 'false'), (EMAIL_LOCAL + 'Enabled', 'garbage'),
                               (EMAIL_LOCAL + 'SimulateErrors', 'garbage')):
                candidate = copy.deepcopy(services)
                candidate[host]['environment'][key] = value
                self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        del candidate['packcall.worker']['environment'][EMAIL_LOCAL + 'Enabled']
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        for host in ('packcall.api', 'packcall.worker'):
            candidate[host]['environment'][EMAIL_LOCAL + 'SimulateErrors'] = 'True'
        validate(candidate, networks)

    def test_both_email_profile_and_value_validation(self):
        services, networks = test_profile(http=True)
        validate(services, networks)
        for key, values in ((EMAIL_HTTP + 'Url', ['', 'operator:8000', 'ftp://operator:8000',
                                                   'http://user:secret@operator:8000',
                                                   'http://operator:8000/?query=marker',
                                                   'http://operator:8000/#fragment', 'http:// operator:8000']),
                            (EMAIL_HTTP + 'TimeoutSeconds', ['', 'NaN', 'inf', '0', '-1', '31', 'abc'])):
            for value in values:
                candidate = copy.deepcopy(services)
                for host in ('packcall.api', 'packcall.worker'):
                    candidate[host]['environment'][key] = value
                self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        for host in ('packcall.api', 'packcall.worker'):
            candidate[host]['environment'][EMAIL_HTTP + 'TimeoutSeconds'] = '0.000000001'
            candidate[host]['environment'][EMAIL_HTTP + 'Url'] = 'https://operator:8443/'
        validate(candidate, networks)
        for key, value in ((EMAIL_HTTP + 'Url', 'http://other:9000'),
                           (EMAIL_HTTP + 'TimeoutSeconds', '6'),
                           (EMAIL_HTTP + 'SimulateErrors', 'true'),
                           (EMAIL_HTTP + 'Enabled', 'false'),
                           (EMAIL_LOCAL + 'SimulateErrors', 'true')):
            candidate = copy.deepcopy(services)
            candidate['packcall.worker']['environment'][key] = value
            if key == EMAIL_LOCAL + 'SimulateErrors':
                candidate['packcall.worker']['environment'][EMAIL_HTTP + 'SimulateErrors'] = 'true'
            self.assert_rejected(candidate, networks)

    def test_email_emulator_health_dependency_and_networks(self):
        services, networks = test_profile(http=True)
        candidate = copy.deepcopy(services)
        del candidate['packcall.worker']['depends_on']['packcall.test-email-operator']
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.worker']['depends_on']['packcall.test-email-operator']['condition'] = 'service_started'
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        del candidate['packcall.test-email-operator']
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        for host in ('packcall.api', 'packcall.worker'):
            candidate[host]['environment'][EMAIL_HTTP + 'Enabled'] = 'false'
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        del candidate['packcall.worker']['environment'][EMAIL_HTTP + 'Enabled']
        self.assert_rejected(candidate, networks)
        for service in ('packcall.worker', 'packcall.test-email-operator', 'packcall.migrator'):
            candidate = copy.deepcopy(services)
            candidate[service]['networks']['edge'] = None
            self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.api']['networks'] = {'default': None}
        self.assert_rejected(candidate, networks)
        for name, value in (('default', {'internal': False}), ('edge', {'internal': True})):
            candidate_networks = copy.deepcopy(networks)
            candidate_networks[name] = value
            self.assert_rejected(services, candidate_networks)
        candidate_networks = copy.deepcopy(networks)
        candidate_networks['external'] = {}
        self.assert_rejected(services, candidate_networks)

    def test_test_forbids_legacy_test_settings_and_secrets(self):
        services, networks = test_profile(http=True)
        for host in ('packcall.api', 'packcall.worker', 'packcall.migrator'):
            for key, value in (('TEST_SENDER_MODE', 'http'), ('TEST_SIMULATE_ERRORS', 'false'),
                               ('TEST_OPERATOR_URL', 'http://operator:8000'),
                               ('TEST_OPERATOR_TIMEOUT_SECONDS', '5'), ('TELEGRAM_SEND_MODE', 'fake'),
                               ('TELEGRAM_BOT_TOKEN', '123:marker'), ('TELEGRAM_TEST_CHAT_ID', '12345'),
                               ('Operators__EmailMockAgnostic__Enabled', 'true'),
                               ('Operators__EmailMockAgnosticHttp__Enabled', 'true'),
                               ('Operators__telegram-bot__Enabled', 'true'),
                               ('Operators__email__Unknown__Enabled', 'true')):
                candidate = copy.deepcopy(services)
                candidate[host]['environment'][key] = value
                self.assert_rejected(candidate, networks)
        for key, value in ((EMAIL_LOCAL + 'Enabled', 'true'), (TELEGRAM + 'Enabled', 'false'),
                           ('TELEGRAM_API_BASE_URL', 'http://packcall.test-telegram:8000')):
            candidate = copy.deepcopy(services)
            candidate['packcall.migrator']['environment'][key] = value
            self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.migrator']['environment']['PACKCALL_ENVIRONMENT'] = 'prod'
        self.assert_rejected(candidate, networks)

    def test_telegram_test_overlay_and_url_dependency(self):
        services, networks = test_profile(http=True, telegram=True)
        validate(services, networks)
        for value in ('', 'http://api.telegram.org', 'http://packcall.test-telegram:8001',
                      'http://other:8000', 'http://user:secret@packcall.test-telegram:8000',
                      'http://packcall.test-telegram:8000/?q=1'):
            candidate = copy.deepcopy(services)
            for host in ('packcall.api', 'packcall.worker'):
                candidate[host]['environment']['TELEGRAM_API_BASE_URL'] = value
            self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.worker']['environment']['TELEGRAM_API_BASE_URL'] = 'http://other:8000'
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.api']['environment'][TELEGRAM + 'Enabled'] = 'false'
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        del candidate['packcall.worker']['depends_on']['packcall.test-telegram']
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.worker']['depends_on']['packcall.test-telegram']['condition'] = 'service_started'
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        del candidate['packcall.test-telegram']
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        for host in ('packcall.api', 'packcall.worker'):
            candidate[host]['environment'][TELEGRAM + 'Enabled'] = 'false'
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.worker']['environment'][TELEGRAM + 'Enabled'] = 'false'
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.api']['environment'][TELEGRAM + 'Enabled'] = 'garbage'
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.api']['ports'] = []
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.api']['ports'] = [{'target': 8080, 'published': '8080', 'protocol': 'tcp'}]
        self.assert_rejected(candidate, networks)

    def test_prod_disabled_profile_without_credentials(self):
        services, networks = prod_profile()
        validate(services, networks)
        validate(services, None)
        candidate = copy.deepcopy(services)
        candidate['packcall.api']['environment'].update({
            EMAIL_LOCAL + 'Enabled': 'true', TELEGRAM + 'Enabled': 'true'})
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.test-email-operator'] = {'networks': {'default': None}}
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.test-telegram'] = {'networks': {'default': None}}
        self.assert_rejected(candidate, networks)
        for host in ('packcall.api', 'packcall.worker', 'packcall.migrator'):
            for key, value in (('TEST_SENDER_MODE', 'inprocess'), ('TEST_SIMULATE_ERRORS', 'false'),
                               ('TELEGRAM_SEND_MODE', 'live'),
                               ('Operators__telegram-bot__Enabled', 'true')):
                candidate = copy.deepcopy(services)
                candidate[host]['environment'][key] = value
                self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.migrator']['environment']['PACKCALL_ENVIRONMENT'] = 'test'
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.worker']['networks']['edge'] = None
        self.assert_rejected(candidate, networks)
        candidate_networks = copy.deepcopy(networks)
        candidate_networks['default'] = {'internal': True}
        self.assert_rejected(services, candidate_networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.api']['ports'] = [{'target': 8080, 'published': '8080', 'protocol': 'tcp'}]
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.api']['ports'] = []
        self.assert_rejected(candidate, networks)

    def test_prod_enabled_overlay_and_secret_boundaries(self):
        services, networks = prod_profile(enabled=True)
        validate(services, networks)
        for host, key, value in (('packcall.api', 'TELEGRAM_BOT_TOKEN', '123:marker'),
                                 ('packcall.migrator', 'TELEGRAM_BOT_TOKEN', '123:marker'),
                                 ('packcall.migrator', 'TELEGRAM_TEST_CHAT_ID', '12345'),
                                 ('packcall.api', 'TELEGRAM_TEST_CHAT_ID', 'not-a-number'),
                                 ('packcall.worker', 'TELEGRAM_TEST_CHAT_ID', '0'),
                                 ('packcall.worker', 'TELEGRAM_TEST_CHAT_ID', '23456'),
                                 ('packcall.worker', 'TELEGRAM_BOT_TOKEN', '   '),
                                 ('packcall.worker', TELEGRAM + 'Enabled', 'false'),
                                 ('packcall.api', TELEGRAM + 'Enabled', 'garbage'),
                                 ('packcall.api', 'TELEGRAM_API_BASE_URL', 'http://packcall.test-telegram:8000')):
            candidate = copy.deepcopy(services)
            candidate[host]['environment'][key] = value
            self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        del candidate['packcall.api']['environment']['TELEGRAM_TEST_CHAT_ID']
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        del candidate['packcall.worker']['environment']['TELEGRAM_BOT_TOKEN']
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.test-telegram'] = {'networks': {'default': None}}
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.worker']['networks']['edge'] = None
        self.assert_rejected(candidate, networks)
        candidate = copy.deepcopy(services)
        candidate['packcall.api']['ports'] = [{'target': 8080, 'published': '8080', 'protocol': 'tcp'}]
        self.assert_rejected(candidate, networks)


class ComposeProjectFiles(unittest.TestCase):
    def test_dcproj_declares_env_project_and_ordered_additional_files(self):
        path = ROOT / 'docker-compose.dcproj'
        tree = ET.parse(path)
        properties = {node.tag: (node.text or '').strip() for node in tree.findall('./PropertyGroup/*')}
        self.assertEqual('docker-compose.test-http.env', properties['DockerComposeEnvFilePath'])
        self.assertEqual('packcall-test-vs', properties['DockerComposeProjectName'])
        additional = properties['AdditionalComposeFilePaths'].split(';')
        self.assertEqual(['docker-compose.test.yml', 'docker-compose.test-http.yml',
                          'docker-compose.test-telegram.yml'], additional)
        self.assertTrue((ROOT / properties['DockerComposeEnvFilePath']).is_file())
        for name in additional + ['docker-compose.yml', 'docker-compose.override.yml',
                                  'docker-compose.prod.yml', 'docker-compose.prod-telegram.yml',
                                  'docker-compose.env', '.dockerignore']:
            self.assertTrue((ROOT / name).is_file(), name)
        included = {node.attrib.get('Include') for node in tree.findall('.//None')}
        self.assertTrue(set(additional).issubset(included))
        self.assertTrue({'docker-compose.yml', 'docker-compose.override.yml',
                         'docker-compose.prod.yml', 'docker-compose.prod-telegram.yml',
                         'docker-compose.env', properties['DockerComposeEnvFilePath']}.issubset(included))
        solution = (ROOT / 'PackCall.slnx').read_text(encoding='utf-8')
        self.assertIn('<Project Path="docker-compose.dcproj"', solution)

    def test_compose_env_files_have_no_legacy_mode_or_secrets(self):
        for name in ('docker-compose.env', 'docker-compose.test-http.env',
                     'tests/acceptance/operators/acceptance.env'):
            text = (ROOT / name).read_text(encoding='utf-8')
            entries = dict(line.split('=', 1) for line in text.splitlines()
                           if line and not line.startswith('#'))
            self.assertNotIn('TEST_SENDER_MODE', entries, name)
            self.assertNotIn('TELEGRAM_BOT_TOKEN', entries, name)
            self.assertNotIn('TELEGRAM_TEST_CHAT_ID', entries, name)
            self.assertNotIn('TELEGRAM_SEND_MODE', entries, name)
        acceptance = (ROOT / 'tests/acceptance/operators/acceptance.env').read_text(encoding='utf-8')
        acceptance_entries = [line for line in acceptance.splitlines() if line and not line.startswith('#')]
        self.assertFalse(any(line.split('=', 1)[0] == 'PACKCALL_ENVIRONMENT' for line in acceptance_entries))
        self.assertIn('TEST_OPERATOR_URL=http://packcall.test-email-operator:8000',
                      (ROOT / 'docker-compose.test-http.env').read_text(encoding='utf-8'))


if __name__ == '__main__':
    unittest.main()
