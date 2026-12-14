import sys,glob,xml.etree.ElementTree as ET
ns={'t':'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}
for f in glob.glob(sys.argv[1]):
    r=ET.parse(f).getroot()
    for u in r.iterfind('.//t:UnitTestResult',ns):
        if u.get('outcome')=='Failed':
            print('=== '+u.get('testName'))
            m=u.find('.//t:Message',ns); st=u.find('.//t:StackTrace',ns)
            print((m.text or '')[:3000])
            print('\n'.join([l for l in (st.text or '').splitlines() if 'BeagleTerm' in l][:6]))
