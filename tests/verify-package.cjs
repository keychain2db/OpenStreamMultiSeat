const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const { verifyWebAssets, verifyWebEntrypoints } = require('./verify-web-assets.cjs');
const { verifyApolloPackage } = require('./verify-apollo-package.cjs');
const root = path.resolve(__dirname, '..');
const source = path.join(root, 'Core/wwwroot');
const publish = path.resolve(process.argv[2] || path.join(root,'Core/Installer/publish'));
const buildCandidates = [
  path.join(root,'bin/Release/net10.0-windows/win-x64/wwwroot'),
  path.join(root,'bin/Release/net10.0-windows/wwwroot'),
];
const build = buildCandidates.find(candidate => fs.existsSync(candidate));
assert.ok(build, 'Could not find the Release web assets in either runtime-specific or framework-only output');
const hash = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const result = { dictionaries: [], installer: {}, package: [] };
assert.equal(hash(path.join(root,'THIRD_PARTY_NOTICES.md')),hash(path.join(publish,'THIRD_PARTY_NOTICES.md')));
assert.equal(hash(path.join(root,'Core/Installer/Languages/InnoSetup-LICENSE.txt')),hash(path.join(publish,'licenses/InnoSetup-LICENSE.txt')));
const languages=JSON.parse(fs.readFileSync(path.join(root,'Core/Localization/locales.json'),'utf8')).locales;
assert.ok(!fs.existsSync(path.join(publish, 'Sunshine')), 'Standalone backend must not be packaged');
for (const directory of ['remoteidd-pkg', 'osmspad-pkg'])
  assert.ok(!fs.existsSync(path.join(publish, directory)), 'Experimental package must not be distributed: ' + directory);
verifyApolloPackage(path.join(publish, 'Apollo'));
result.webAssets = {
  entrypoints: verifyWebEntrypoints(source),
  build: verifyWebAssets(source, build, 'build'),
  publish: verifyWebAssets(source, path.join(publish, 'wwwroot'), 'publish'),
};
for (const lang of languages) {
  const relative = 'locales/' + lang + '.json';
  const original = path.join(source,relative);
  const published = path.join(publish,'wwwroot',relative);
  result.dictionaries.push({ language:lang,keys:Object.keys(JSON.parse(fs.readFileSync(original,'utf8'))).length,path:'/locales/'+lang+'.json',sha256:hash(published) });
}
for (const relative of ['OpenStreamMS.exe','OpenStreamMS.dll','hostfxr.dll','coreclr.dll','FreeRDP/wfreerdp.exe','Apollo/sunshine.exe','steam/osms-steamhook.dll','steam/osms-steam.exe']) {
  assert.ok(fs.existsSync(path.join(publish,relative)), 'Missing package file:' + relative);
  result.package.push(relative);
}
assert.ok(fs.readdirSync(path.join(publish,'drivers')).some(f=>f.startsWith('ViGEmBus')));
assert.ok(fs.readdirSync(path.join(publish,'drivers')).some(f=>f.startsWith('HidHide')));
const script = fs.readFileSync(path.join(root,'Core/Installer/setup.iss'),'utf8');
const languageSection=fs.readFileSync(path.join(root,'Core/Installer/languages.generated.iss'),'utf8');
assert.match(languageSection,/Name: "russian"; MessagesFile: "compiler:Languages\\Russian.isl"/);
assert.equal([...languageSection.matchAll(/^Name:/gm)].length,22);
const section = fs.readFileSync(path.join(root,'Core/Installer/messages.generated.iss'),'utf8');
const entries = lang => Object.fromEntries([...section.matchAll(new RegExp('^'+lang+'\\.([^=]+)=(.*)$','gm'))].map(m=>[m[1],m[2].trim()]));
const english=entries('english'),russian=entries('russian');
assert.deepEqual(Object.keys(english).sort(),Object.keys(russian).sort());
for (const [key,value] of Object.entries(russian)) {
  assert.match(value,/[А-Яа-яЁё]/,key);
  assert.deepEqual(value.match(/%\w|\{[^}]+\}/g)||[],english[key].match(/%\w|\{[^}]+\}/g)||[],key);
}
result.installer={languages:22,russianCustomMessages:Object.keys(russian).length,standardLanguageResource:'compiler:Languages\\Russian.isl',appId:script.match(/^AppId=(.*)$/m)[1].trim(),product:'OpenStreamMS'};
console.log(JSON.stringify(result,null,2));
