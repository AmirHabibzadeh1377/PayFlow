import http from 'k6/http';
import { Counter, Trend, Rate } from 'k6/metrics';
import exec from 'k6/execution';
const accepted = new Counter('accepted');
const errors = new Rate('unexpected');
const latency = new Trend('accept_ms',true);
const test=__ENV.MODE||'healthy';
const ramp=[['warm',10,'0s','30s'],['r10',10,'30s','120s'],['r50',50,'150s','120s'],['r100',100,'270s','120s']];
export const options={
 scenarios:Object.fromEntries(ramp.map(([name,rate,startTime,duration])=>[name,{
   executor:'constant-arrival-rate',rate,timeUnit:'1s',duration,startTime,preAllocatedVUs:Math.max(30,rate*2),maxVUs:Math.max(30,rate*2)
 }])),
 summaryTrendStats:['avg','p(95)','p(99)','max'],
 thresholds:{'accept_ms{phase:r50}':['p(95)<250'],'unexpected{phase:r50}':['rate<0.01'],dropped_iterations:['count==0'],unexpected:['rate==0'],accepted:['count>=19496']}
};
export default function(){
 const phase=exec.scenario.name;
 const i=exec.scenario.iterationInTest;
 const key='load-'+__ENV.RUN+'-'+phase+'-'+(test==='duplicate'?Math.floor(i/5):i);
 const r=http.post((__ENV.URL||'http://127.0.0.1:5180')+'/api/v1/payments',
 JSON.stringify({orderId:key,amountMinor:12500,currency:'AED',paymentMethodToken:test==='lost'?'tok_demo_lost':'tok_demo_approved'}),
 {headers:{Authorization:'Bearer '+__ENV.TOKEN,'Content-Type':'application/json','Idempotency-Key':key}});
 const ok=r.status===202;
 accepted.add(ok?1:0,{phase});errors.add(!ok,{phase});latency.add(r.timings.duration,{phase});
}
