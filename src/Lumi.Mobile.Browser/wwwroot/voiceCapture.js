// The dictation microphone's capture, on the audio thread: what it hears, mixed down to one channel and handed to the
// page about every 40 ms. The page turns it into the 16 kHz the PC's speech model hears.
class LumiVoiceCapture extends AudioWorkletProcessor {
    constructor() {
        super();
        this.chunk = new Float32Array(Math.round(sampleRate / 25));
        this.length = 0;
        this.open = true;
        // Closing: what was heard so far goes first, then the page hears that nothing more will come.
        this.port.onmessage = event => {
            if (event.data !== 'flush')
                return;
            this.post();
            this.open = false;
            this.port.postMessage('flushed');
        };
    }

    process(inputs) {
        const channels = inputs[0];
        if (this.open && channels && channels.length > 0) {
            const frames = channels[0].length;
            for (let frame = 0; frame < frames; frame++) {
                let sum = 0;
                for (let channel = 0; channel < channels.length; channel++)
                    sum += channels[channel][frame];
                this.chunk[this.length++] = sum / channels.length;
                if (this.length === this.chunk.length)
                    this.post();
            }
        }
        return this.open;
    }

    post() {
        if (this.length === 0)
            return;
        const samples = this.chunk.slice(0, this.length);
        this.port.postMessage(samples, [samples.buffer]);
        this.length = 0;
    }
}

registerProcessor('lumi-voice-capture', LumiVoiceCapture);
