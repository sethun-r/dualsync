class StereoOut extends AudioWorkletProcessor {
  constructor(){super();this.pcm=new Int16Array(2048);this.used=0;}
  process(inputs){
    const channels=inputs[0], left=channels[0], right=channels[1]||left;
    if(!left)return true;
    for(let i=0;i<left.length;i++){
      this.pcm[this.used++]=Math.max(-32768,Math.min(32767,Math.round(left[i]*32768)));
      this.pcm[this.used++]=Math.max(-32768,Math.min(32767,Math.round(right[i]*32768)));
      if(this.used===2048){
        this.port.postMessage(this.pcm.buffer,[this.pcm.buffer]);
        this.pcm=new Int16Array(2048);this.used=0;
      }
    }
    // Output remains silent. Only the native renderer plays the local copy.
    return true;
  }
}
registerProcessor('dual-pcm',StereoOut);
