"""배포 파일(Scu.Assets.exe)에 들어가는 라이브러리의 고지문 THIRD-PARTY-NOTICES.txt를 만든다.
패키지를 바꾸면 `dotnet restore` 뒤에 다시 실행한다: python gen_notices.py <Apache-2.0 전문 파일>
모르는 라이선스가 나오면 멈춘다(확인하고 KNOWN에 더한다)."""
import glob, json, os, re, sys

here = os.path.dirname(os.path.abspath(__file__))
root = os.path.expanduser('~/.nuget/packages/')
# 라이선스를 식별자로 적지 않은 패키지: 패키지의 LICENSE나 저장소에서 확인한 값
KNOWN = {'FixedMathSharp': 'MIT', 'K4os.Compression.LZ4': 'MIT', 'K4os.Compression.LZ4.Streams': 'MIT', 'K4os.Hash.xxHash': 'MIT', 'VGAudio': 'MIT'}
MIT = '''Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.'''
BSD2 = '''Redistribution and use in source and binary forms, with or without modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following disclaimer in the documentation and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.'''
BSD3 = BSD2.replace('\n\nTHIS SOFTWARE', '\n3. Neither the name of the copyright holder nor the names of its contributors may be used to endorse or promote products derived from this software without specific prior written permission.\n\nTHIS SOFTWARE')
texts = {'MIT': MIT, 'BSD-2-Clause': BSD2, 'Apache-2.0': open(sys.argv[1], encoding='utf-8').read().strip()}

assets = json.load(open(os.path.join(here, 'obj', 'project.assets.json'), encoding='utf-8-sig'))
line = '=' * 78
out = ['Scu.Assets third-party notices', '', 'Scu.Assets.exe includes the following components, and the .NET runtime (MIT, (c) .NET Foundation and Contributors).', '']
extra, used = [], set()
for key, info in sorted(assets['targets']['net10.0'].items()):
    if all(f.endswith('_._') for f in info.get('runtime', {})) and not info.get('native') and not info.get('runtimeTargets'):
        continue   # 배포 파일에 들어가지 않는다
    name, version = key.split('/')
    folder = root + name.lower() + '/' + version
    spec = open(glob.glob(folder + '/*.nuspec')[0], encoding='utf-8-sig').read()
    tag = lambda t: (re.search(rf'<{t}(?: [^>]*)?>(.*?)</{t}>', spec, re.S) or [None, ''])[1].strip()
    lic = KNOWN.get(name) or tag('license')
    if lic not in texts:
        sys.exit(f'unknown license: {key}: {lic or tag("licenseUrl")}')
    used.add(lic)
    owner = tag('copyright') or tag('authors')
    out.append(f'- {name} {version} | {lic} | {owner if re.search("copyright|©|^\\(c\\)", owner, re.I) else "Copyright (c) " + re.sub(r"^\(c\) ", "", owner)}' + (f' | {tag("projectUrl")}' if tag('projectUrl') else ''))
    for f in sorted(os.listdir(folder)):
        if re.fullmatch(r'(third-?party-?notices.*|notice.*)', f, re.I):
            text = open(os.path.join(folder, f), encoding='utf-8-sig', errors='replace').read().strip()
            if text not in [t for _, t in extra]: extra.append((f'{name} {version}: {f}', text))
out += ['', 'CUE4Parse also contains native code from ACL (MIT, Nicholas Frechette & Animation Compression Library contributors),', 'Brotli (MIT, the Brotli Authors), Zydis (MIT, Florian Bernd and Joel Hoener) and Zstandard (BSD, Meta Platforms, Inc.).']
texts['BSD-3-Clause (Zstandard)'] = BSD3
used.add('BSD-3-Clause (Zstandard)')
for lic in sorted(used): out += ['', line, lic, line, '', texts[lic]]
for title, text in extra: out += ['', line, title, line, '', text]
data = '\n'.join(out).replace('\r\n', '\n') + '\n'
open(os.path.join(here, 'THIRD-PARTY-NOTICES.txt'), 'w', encoding='utf-8', newline='\r\n').write(data)
print(len(data), 'chars', len(extra), 'extra notices', sorted(used))
