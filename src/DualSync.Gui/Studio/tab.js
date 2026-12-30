'use strict';
const key=location.hash.slice(1), statusLine=document.getElementById('state'), action=document.getElementById('action');
history.replaceState(null,'','/');
let stream,context,worklet,source,socket;
const ready='Ready. Start with your volume low and wait for Clock locked in DualSync.';
function end(message){
  if(stream&&socket?.readyState===WebSocket.OPEN)socket.send(new ArrayBuffer(0));
  if(stream)stream.getTracks().forEach(t=>t.stop());
  source?.disconnect();worklet?.disconnect();context?.close().catch(()=>{});
  stream=context=worklet=source=null;
  action.className='';action.textContent='Share tab audio';
  action.disabled=socket?.readyState!==WebSocket.OPEN;statusLine.textContent=message;
}
if(!/^[0-9A-F]{64}$/.test(key)){
  statusLine.textContent='Open a fresh browser page from DualSync on this laptop.';
}else if(!navigator.mediaDevices?.getSupportedConstraints().suppressLocalAudioPlayback){
  statusLine.textContent='Open this from DualSync in a current version of Chrome or Edge. This browser cannot suppress the original sound.';
}else{
  socket=new WebSocket('ws://'+location.host+'/pcm','dual.'+key);
  socket.onopen=()=>end(ready);
  socket.onclose=()=>end('Disconnected. Close any other DualSync browser page, then reopen from a running Browser tab session.');
}
action.onclick=async()=>{
  if(stream){end('Sharing stopped. The original tab now plays normally.');return;}
  action.disabled=true;
  try{
    context=new AudioContext({sampleRate:48000});
    const resumed=context.resume();
    stream=await navigator.mediaDevices.getDisplayMedia({
      video:{displaySurface:'browser'},audio:{suppressLocalAudioPlayback:true,channelCount:2},
      selfBrowserSurface:'exclude',systemAudio:'exclude',surfaceSwitching:'exclude',monitorTypeSurfaces:'exclude'
    });
    const [audio]=stream.getAudioTracks(),[video]=stream.getVideoTracks();
    if(video)video.enabled=false;
    if(video?.getSettings().displaySurface!=='browser'||!audio)
      throw Error('Select a browser tab with “Also share tab audio” enabled.');
    if(audio.getSettings().suppressLocalAudioPlayback!==true)
      throw Error('This tab cannot suppress its direct sound. Try a current Chrome or Edge version.');
    if(!context||socket.readyState!==WebSocket.OPEN)throw Error('Open this page again from DualSync.');
    const active=stream;
    stream.getTracks().forEach(t=>t.onended=()=>{if(stream===active)end('Tab sharing ended.');});
    await resumed;
    await context.audioWorklet.addModule('/pcm.js');
    if(stream!==active)return;
    source=context.createMediaStreamSource(new MediaStream([audio]));
    worklet=new AudioWorkletNode(context,'dual-pcm',{channelCount:2,channelCountMode:'explicit',outputChannelCount:[2]});
    worklet.port.onmessage=e=>{
      if(stream===active&&socket.readyState===WebSocket.OPEN&&socket.bufferedAmount<20480)socket.send(e.data);
    };
    source.connect(worklet).connect(context.destination);
    statusLine.textContent='Sending tab audio to DualSync. Keep this page open.';
    action.disabled=false;action.className='live';action.textContent='Stop sharing tab';
  }catch(e){
    end(e.name==='NotAllowedError'?'Sharing cancelled or denied. Select a tab to try again.':e.message);
  }
};
window.addEventListener('pagehide',()=>{end('Disconnected.');socket?.close();});
