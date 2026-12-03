const assert=require('node:assert/strict');
const crypto=require('node:crypto');
const fs=require('node:fs');
const os=require('node:os');
const path=require('node:path');
const {spawn,spawnSync}=require('node:child_process');
const {Server,utils}=require('ssh2');
const temporary=fs.mkdtempSync(path.join(os.tmpdir(),'pa-two-hosts-'));
const localTemp=fs.realpathSync(os.tmpdir());
const serverBinary=process.env.POCKETADMIN_TEST_SFTP_SERVER??
  (process.platform==='win32'?path.join(process.env.SystemRoot,'System32','OpenSSH','sftp-server.exe'):'/usr/lib/openssh/sftp-server');
const delay=ms=>new Promise(resolve=>setTimeout(resolve,ms));

async function fixture(name,total){
  const home=path.join(temporary,name);
  fs.mkdirSync(home);
  const key=path.join(temporary,name+'-fixture-key');
  assert.equal(spawnSync('ssh-keygen',['-t','ed25519','-N','','-f',key]).status,0);
  const hostKey=fs.readFileSync(key);
  const publicKey=utils.parseKey(fs.readFileSync(key+'.pub'));
  const digest=crypto.createHash('sha256').update(publicKey.getPublicSSH()).digest('base64').replace(/=+$/,'');
  const clients=new Set(), workers=new Set();
  const server=new Server({hostKeys:[hostKey]},client=>{
    clients.add(client);
    client.on('error',()=>{});
    client.on('close',()=>clients.delete(client));
    client.on('authentication',context=>{
      if(context.method!=='publickey'||context.username!=='fixture'||
        !context.key.data.equals(publicKey.getPublicSSH())||
        (context.signature && publicKey.verify(context.blob,context.signature,context.hashAlgo)!==true))
        return context.reject(['publickey']);
      context.accept();
    });
    client.on('ready',()=>client.on('session',accept=>{
      const session=accept();
      session.on('pty',open=>open());
      session.on('shell',open=>{
        const channel=open();
        channel.on('error',()=>{});
        channel.on('data',bytes=>channel.write(Buffer.concat([Buffer.from(name+':'),bytes])));
      });
      session.on('exec',(open,_,request)=>{
        const channel=open(), command=request.command;
        const bootstrap={hostname:name,'uname -r':'fixture','cat /proc/uptime':'100 1'};
        let body='';
        if(command in bootstrap) body=bootstrap[command];
        else if(command === 'export LC_ALL=C; command -v docker >/dev/null 2>&1 || exit 127; docker --version')
          body='Docker version 29.0.0, build fixture\n';
        else if(command === "export LC_ALL=C; docker container ls --all --no-trunc --format '{{json .}}'")
          body=JSON.stringify({ID:'1234567890123456', Names:name+'-container', Image:'fixture', State:'running', Status:'Up 2 hours', Ports:''})+'\n';
        // Завершаем TCP без SSH DISCONNECT, как при потере сети.
        else if(command==='fixture-drop') setTimeout(()=>{for(const peer of clients)peer._sock.destroy();},150);
        else if(command.includes('list-unit-files')) body=name+'.service enabled enabled\n';
        else if(command.includes('list-units')) body=name+'.service loaded active running Fixture\n';
        else if(command.includes('@stat')) body='@stat\ncpu '+total+' 0 0 80 0 0 0 0\n';
        else assert.fail('Unexpected fixture command');
        channel.write(body);
        channel.exit(0);
        channel.end();
      });
      session.on('subsystem',(open,reject,request)=>{
        if(request.name!=='sftp')return reject();
        const worker=spawn(serverBinary,['-d',home],{cwd:home});
        workers.add(worker);
        const channel=open();
        channel.on('error',()=>{});
        worker.stdin.on('error',()=>{});
        worker.stderr.resume();
        worker.on('error',()=>channel.close());
        worker.on('close',()=>{workers.delete(worker);channel.end();});
        channel.on('close',()=>worker.kill());
        channel.pipe(worker.stdin);
        worker.stdout.pipe(channel);
      });
    }));
  });
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
  return {home,clients,workers,server,args:[String(server.address().port),'SHA256:'+digest,key]};
}

(async()=>{
  const fixtures=await Promise.all([fixture('alpha',12),fixture('beta',19)]);
  let code;
  try{
    const child=spawn('dotnet',[path.join(__dirname,'bin','Debug','net11.0','ProfilesChecks.dll'),...fixtures.flatMap(f=>f.args)],{stdio:'inherit'});
    const timeout=setTimeout(()=>child.kill(),75000);
    code=await new Promise(resolve=>child.on('close',resolve));
    clearTimeout(timeout);
    assert.equal(code,0);
    for(let i=0;i<40&&fixtures.some(f=>f.clients.size||f.workers.size);i++)await delay(50);
    for(const f of fixtures){
      assert.equal(f.clients.size,0,'All SSH connections closed');
      assert.equal(f.workers.size,0,'All SFTP subprocesses closed');
    }
    assert.equal(fs.readFileSync(path.join(fixtures[0].home,'isolation.txt'),'utf8'),'alpha-data');
    assert.equal(fs.readFileSync(path.join(fixtures[1].home,'isolation.txt'),'utf8'),'beta-data');
    console.log('No SSH connections or SFTP subprocesses left in either fixture.');
  }finally{
    for(const f of fixtures){
      for(const client of f.clients)client.end();
      for(const worker of f.workers)worker.kill();
      await new Promise(resolve=>f.server.close(resolve));
    }
    const resolved=fs.realpathSync(temporary);
    assert.equal(path.dirname(resolved),localTemp);
    assert.ok(path.basename(resolved).startsWith('pa-two-hosts-'));
    fs.rmSync(resolved,{recursive:true,force:true,maxRetries:3});
  }
})().catch(err=>{console.error(err);process.exitCode=1;});
