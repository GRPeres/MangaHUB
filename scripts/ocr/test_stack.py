"""Run only against the disposable mh-ocr-test Compose stack with empty lab mounts."""
import json
import secrets
import subprocess
import time
import urllib.request
import urllib.error
import http.cookiejar
import zipfile
from pathlib import Path
from uuid import uuid4

import cv2
import numpy as np


def sql(query):
    return subprocess.check_output(["docker", "exec", "mh-ocr-test-postgres-1", "psql",
                                    "-U", "mangahub", "-At", "-v", "ON_ERROR_STOP=1", "-c", query], text=True).strip()


def call(path="", data=None, status=200):
    url = "http://127.0.0.1:15089" + (path if path.startswith("/auth") else "/api/admin/text-extraction"+path)
    request = urllib.request.Request(url, None if data is None else json.dumps(data).encode(),
                                     {"Content-Type": "application/json"})
    try:
        response = client.open(request)
    except urllib.error.HTTPError as error:
        response = error
    assert response.code == status, (path, response.code, response.read()[:150])
    if status < 300:
        return json.load(response)


def wait():
    for _ in range(120):
        run = call("/run")
        if run["state"] not in ("Queued","Running","Waiting for memory"):
            return run
        time.sleep(.25)
    raise TimeoutError()


def session():
    return urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))


if __name__ == "__main__":
    assert sql("select count(*) from users") == "0", "Use a fresh disposable test stack"
    client = session()
    call(status=401)
    pwd = secrets.token_hex(18)+"!X2"
    for name in ["labadmin","labreader"]:
        client = session()
        call("/auth/register", dict(username=name,password=pwd,email=name+"@example.org"),201)
        if name == "labadmin":
            admin = client
    call(status=403)
    sql("""update users set "Role"='test' where "Username"='labreader'""")
    call(status=403)
    client = admin
    series = str(uuid4())
    sql(f"""insert into series values ('{series}','Sample','','','ongoing','mangadex-cache','{series}',now())""")
    for source, language in [('active','en'), ('archive','ja')]:
        chapter = str(uuid4())
        folder = Path('.artifacts', 'lab-'+source, series)
        folder.mkdir(exist_ok=True)
        path = folder/(chapter+'.cbz')
        with zipfile.ZipFile(path,'w') as cbz:
            image = np.full((1200,800,3),255,np.uint8)
            cbz.writestr('02.png',cv2.imencode('.png',image)[1].tobytes())
            cv2.putText(image,'HELLO WORLD',(60,200),cv2.FONT_HERSHEY_SIMPLEX,2,(0,0,0),3)
            cbz.writestr('01.png',cv2.imencode('.png',image)[1].tobytes())
            cbz.writestr('03.png',b'broken')
        sql(f"""insert into chapters ("Id","SeriesId","ChapterNumber","Language","ImageQuality","Title","SourceId","PageCount","FileHash","CreatedAt")
          values ('{chapter}','{series}','1','{language}','original','','{chapter}',3,'',now())""")
        state = call()
        assert any(c['id']==chapter for c in state['chapters'])
        page = '/page/'+chapter+'/'
        args = dict(chapterId=chapter,pageIndex=0,mode='compare',engine='small')
        call('/run',args)
        call('/run',args,409)
        assert wait()['state']=='Completed',call('/run')
        preview = call(page+'0')
        assert len(preview['results']) == (3 if language=='ja' else 2)
        assert any(r['engine']=='hybrid' for r in preview['results'])
        call('/run',dict(args,direction='invalid'),400)
        call('/run',dict(args,mode='page',direction='ltr'))
        assert wait()['state']=='Completed'
        assert {r['direction'] for r in call(page+'0')['results']} == {'auto','ltr'}
        for result in preview['results']:
            output = result['output']
            print(result['engine'], output['elapsedMs'], output['peakMiB'], output['cold'])
            assert output['regions'][0]['text']=='HELLO WORLD'
        call('/reference',dict(page=preview['page'],regions=output['regions']))
        call('/run',dict(args,mode='benchmark'))
        assert all(s['accuracy']==1 for s in wait()['scores'])
        call('/run',dict(args,mode='chapter'))
        assert wait()['state']=='Failed'
        assert call(page+'1')['results'][0]['output']['regions']==[]
        run=call('/run',dict(args,mode='benchmark'))
        call('/cancel',run['id'])
        assert wait()['state']=='Cancelled'
        assert path.exists()
    assert sql('select count(*) from chapters where "LastReaderOpenedAt" is not null')=="0"
    print("Stack checks passed")
