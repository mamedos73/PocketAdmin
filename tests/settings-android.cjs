const {execFileSync}=require('node:child_process');
const adb=process.env.ADB_PATH || 'adb';
const pkg='com.companyname.pocketadmin';
const run=(...args)=>execFileSync(adb,[...args],{timeout:16000,maxBuffer:4000000}).toString();
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
const box=n=>n.bounds.match(/\d+/g).map(Number);
const ui=()=>[...run('exec-out','uiautomator','dump','/proc/self/fd/1').matchAll(/<node\b[^>]+>/g)].map(m=>Object.fromEntries([...m[0].matchAll(/([\w-]+)="([^"]*)"/g)].map(a=>a.slice(1)))).filter(n=>{const [a,b,c,d]=box(n);return c>a&&d>b;});
const find=(rows,...labels)=>rows.find(n=>labels.includes(n.text)||labels.includes(n['content-desc']));
function tap(n){ if(!n)throw Error('Expected control not available');const [x,y,r,b]=box(n);run('shell','input','touchscreen','tap',String((x+r)>>1),String((y+b)>>1));}
async function wait(predicate,label){for(let i=0;i<5;i++){const rows=ui();if(predicate(rows))return rows;await sleep(250);}throw Error(label);}
const setting=(rows)=>rows.find(n=>['Язык интерфейса','Interface language'].includes(n['content-desc'])&&(n.clickable==='true'||n.class==='android.widget.EditText'))??rows.find(n=>n.class==='android.widget.EditText'&&['Системный язык','System default','Русский','English'].includes(n.text));
const tabs={overview:['Обзор','Overview'],files:['Файлы','Files'],terminal:['Терминал','Terminal'],services:['Службы','Services'],settings:['Настройки','Settings']};
function tab(name){
 const n=ui().filter(n=>tabs[name].includes(n.text)||tabs[name].includes(n['content-desc'])).filter(n=>n.clickable==='true').at(-1)
  ??ui().filter(n=>tabs[name].includes(n.text)||tabs[name].includes(n['content-desc'])).at(-1);
 if(n?.selected!=='true')tap(n);
}
async function setLanguage(target){
 const current=await wait(rows=>!!setting(rows),'Language picker missing');
 if(setting(current).text?.split(', ').at(-1)===target)return current; tap(setting(current));
 const option=await wait(rows=>rows.some(n=>n.text===target&&n.clickable==='true')||rows.filter(n=>n.text===target).length>=1,'Language option unavailable');
 tap(option.find(n=>n.text===target&&n.clickable==='true')??option.filter(n=>n.text===target).at(-1));
 const systemChoices=['System default','Системный язык']; const chosen=await wait(rows=>{const label=setting(rows)?.text?.split(', ').at(-1); return label===target||systemChoices.includes(label)&&systemChoices.includes(target);},'Language not selected');
 return chosen;
}
function terms(ru,en){return [ru,en];}
const has=(rows,pair)=>!!find(rows,...pair);
const back=terms('Назад','Back');
function swipe(up){
 const [,,x,y]=box(ui()[0]);
 run('shell','input','touchscreen','swipe',String(Math.round(x/2)),String(Math.round(y*(up?.78:.31))),String(Math.round(x/2)),String(Math.round(y*(up?.31:.78))),'350');
}
async function control(pair){
 for(let i=0;i<7;i++){
   const rows=ui(), button=rows.find(n=>n.clickable==='true'&&(pair.includes(n.text)||pair.includes(n['content-desc'])))??find(rows,...pair);
   if(button)return button;
   swipe(true);
 }
 throw Error('Missing setting: '+pair[1]);
}
let localeIndex=1;
async function openCheck(link,must,forbidden=[],close=back){
 tap(await control(link));
 await wait(rows=>!!find(rows,must[localeIndex]),'Missing '+must[1]);
 let rows=ui();
 if(forbidden.some(pair=>has(rows,pair)))throw Error('Unexpected sector contents: '+link[1]);
 if(find(rows,...close))tap(find(rows,...close));
 else run('shell','input','keyevent','4');
 console.log('PASS page',link[1]);
}
async function categoryChecks(){
 const oldChoice=setting(await wait(rows=>!!setting(rows),'Language picker missing')).text.split(', ').at(-1);
 const bg=terms('Настройки мониторинга','Monitoring settings'), poll=terms('Интервал опроса (5–120 с)','Polling interval (5–120 s)');
 const alerts=terms('Предупреждения','Alerts'), disk=terms('Заполнение диска (%)','Disk usage (%)');
 const history=terms('История','History'), csv=terms('Экспорт CSV','Export CSV');
 for(const lang of ['English','Русский']){
   localeIndex=lang==='English'?1:0;
   await setLanguage(lang);
   const rows=ui();
   if(!find(rows,terms('Внешний вид','Appearance')[localeIndex]) || !rows.some(n=>n.class==='android.widget.EditText'&&/Обычный|Крупный|Standard|Large/.test(n.text)))throw Error('Appearance picker absent');
   await openCheck(terms('Серверы','Servers'),terms('Добавить','Add'));
   await openCheck(terms('SSH-ключ','SSH key'),terms('Приватный ключ Ed25519','Ed25519 private key'));
   await openCheck(terms('Тест SSH','SSH test'),terms('Выполнить тест SSH','Run SSH test'));
   await openCheck(bg,poll,[csv,disk]);
   await openCheck(alerts,disk,[csv,poll]);
   await openCheck(history,csv,[poll,disk]);
   await openCheck(terms('Показать журнал подключения','Show connection log'),terms('Закрыть','Close'),[],terms('Закрыть','Close'));
   await openCheck(terms('Безопасность','Security'),terms('Блокировка приложения','App lock'));
   await openCheck(terms('О программе','About'),terms('Сторонние компоненты','Third-party components'));
   for(let i=0;i<6&&!setting(ui());i++)swipe(false);
   console.log('PASS language and category navigation',lang);
 }
 await setLanguage(['Системный язык','System default'].includes(oldChoice) ? 'Системный язык' : oldChoice);
}

// Run on an unlocked device with a selected profile. The test reads screens and restores the UI language.
(async()=>{
  tab('settings');
  await categoryChecks();
})().catch(error=>{ console.error(error.message.split('\n')[0]);process.exitCode=1; });