#!/bin/bash
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
output="$root/artifacts/tests/qq-playback-identity"
mkdir -p "$output"
fixtures=$(mktemp -d "${TMPDIR:-/tmp}/miplay-qq-playback.XXXXXX")
trap 'rm -rf "$fixtures"' EXIT
python3 - "$fixtures" <<'PY'
import copy,math,pathlib,plistlib,sys
folder=pathlib.Path(sys.argv[1])
def make(songs=None,extra=None):
    objects=['$null'];classes={}
    def add(v):objects.append(v);return plistlib.UID(len(objects)-1)
    def klass(name):
        if name not in classes:classes[name]=add({'$classname':name,'$classes':[name,'NSObject']})
        return classes[name]
    def text(value,mutable=False):
        if value is None:return plistlib.UID(0)
        raw=add(value)
        return add({'$class':klass('NSMutableString'),'NS.string':raw}) if mutable else raw
    def song(fields):
        fields=dict(fields)
        title=fields.pop('title','Synthetic A');artist=fields.pop('artist','Artist');album=fields.pop('album','Album')
        mutable=fields.pop('mutable',False)
        d={'$class':klass('SongInfo'),'songId':fields.pop('id',123),'songName':text(title,mutable),
           'singerInfo':add({'$class':klass('SingerInfo'),'name':text(artist,mutable)}),
           'albumInfo':add({'$class':klass('AlbumInfo'),'name':text(album,mutable)}),
           'song_Duration':fields.pop('seconds',120.0),'downLoadFilepath':text(fields.pop('path','/tmp/qq/synthetic.mflac'),mutable)}
        if 'songPath' in fields:d['songPath']=text(fields.pop('songPath'))
        if fields:raise ValueError(fields)
        return add(d)
    rows=[song(s) for s in (songs if songs is not None else [{}])]
    others=[song(s) for s in (extra or [])]
    main=add({'$class':klass('NSMutableArray'),'NS.objects':rows})
    ex=add({'$class':klass('NSMutableArray'),'NS.objects':others})
    root=add({'$class':klass('ListBase'),'ListData':main,'exListData':ex})
    return {'$archiver':'NSKeyedArchiver','$version':100000,'$objects':objects,
            '$top':{'PlayingList':root,'LastPlayingIndex':99999}}
def save(name,a):folder.joinpath(name+'.bplist').write_bytes(plistlib.dumps(a,fmt=plistlib.FMT_BINARY,sort_keys=False))
def parts(a):
    o=a['$objects'];root=o[a['$top']['PlayingList'].data];array=o[root['ListData'].data];row=o[array['NS.objects'][0].data] if array['NS.objects'] else None
    return o,root,array,row
save('valid',make())
save('mutable',make([{'mutable':True}]))
save('old-index',make([{}, {'id':456,'title':'Synthetic B','path':'/tmp/qq/other.mmp4'}]))
save('ex-list',make([],extra=[{}]))
save('precise-id',make([{'id':9007199254740993}]))
for name,field,value in [('id-bool','id',True),('id-string','id','123'),('id-float','id',123.0),('id-zero','id',0),('id-negative','id',-1),
                         ('duration-bool','seconds',True),('duration-zero','seconds',0.0),('duration-negative','seconds',-1.0),
                         ('duration-nan','seconds',float('nan')),('duration-huge','seconds',86400.01),('duration-tiny','seconds',0.0001),
                         ('relative','path','tmp/qq/a.mflac'),('parent-path','path','/tmp/qq/../a.mflac'),('dot-path','path','/tmp/qq/./a.mflac'),
                         ('double-slash','path','/tmp//qq/a.mflac'),('nul-path','path','/tmp/qq/a\0.mflac'),
                         ('title-nul','title','Bad\0Title'),('title-long','title','x'*4097),('path-long','path','/'+'x'*4096)]:
    save(name,make([{field:value}]))
save('songpath-only',make([{'path':None,'songPath':'/tmp/qq/synthetic.mflac'}]))
a=make();a['$top']['PlayingList']={'CF$UID':a['$top']['PlayingList'].data};save('fake-uid-root',a)
a=make();o,r,arr,row=parts(a);arr['NS.objects'][0]={'CF$UID':arr['NS.objects'][0].data};save('fake-uid-row',a)
a=make();a['$top']['PlayingList']=plistlib.UID(999999);save('uid-out-of-range',a)
a=make();a['$objects'].append(plistlib.UID(len(a['$objects'])));a['$top']['PlayingList']=plistlib.UID(len(a['$objects'])-1);save('uid-self-cycle',a)
a=make();o,r,arr,row=parts(a);arr['NS.objects'][0]=a['$top']['PlayingList'];save('container-cycle',a)
a=make();o,r,arr,row=parts(a);singer=row['singerInfo'];o[singer.data]['name']=singer;save('name-cycle',a)
a=make([{'mutable':True}]);o,r,arr,row=parts(a);name=row['songName'];o[name.data]['NS.string']=name;save('string-cycle',a)
a=make();o,r,arr,row=parts(a);arr['NS.objects']=[arr['NS.objects'][0]]*10001;save('too-many-entries',a)
a=make();a['$objects']+=['$null']*200001;save('too-many-objects',a)
a=make();a['$version']=True;save('bool-version',a)
a=make();a['$archiver']='UnexpectedArchiver';save('wrong-archiver',a)
a=make();a['$top']['root']=a['$top'].pop('PlayingList');save('wrong-root-key',a)
a=make();o,r,arr,row=parts(a);arr['NS.objects']=[];save('unreachable-song',a)
a=make();o,r,arr,row=parts(a);row['songId']={'CF$UID':1};save('fake-uid-field',a)
a=make();o,r,arr,row=parts(a);r['ListData']=a['$top']['PlayingList'];save('list-cycle',a)
a=make();o,r,arr,row=parts(a);o[row['$class'].data]['$classname']='UnexpectedSong';save('wrong-row-class',a)
PY
xcrun swiftc -swift-version 5 -O -module-cache-path "${TMPDIR:-/tmp}/miplay-qq-playback-cache" \
  "$root/native/macos/App/QQMusicLyricsProtocol.swift" "$root/native/macos/App/QQMusicPlaybackArchive.swift" \
  "$root/tests/qq-playback-identity/main.swift" -o "$output/test-identity"
"$output/test-identity" "$fixtures"
