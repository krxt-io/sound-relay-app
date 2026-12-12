"use strict";

class RelayPcm extends AudioWorkletProcessor {
    block = new Float32Array(960 * 2);
    offset = 0;

    process(inputs, outputs) {
        const [left, right = left] = inputs[0];
        for (let i = 0; i < outputs[0][0].length; i++) {
            this.block[this.offset++] = left?.[i] ?? 0;
            this.block[this.offset++] = right?.[i] ?? 0;
            if (this.offset === this.block.length) {
                this.port.postMessage(this.block.buffer, [this.block.buffer]);
                this.block = new Float32Array(960 * 2);
                this.offset = 0;
            }
        }
        // The worklet output stays silent. The browser keeps playing the original tab locally.
        return true;
    }
}

registerProcessor("relay-pcm", RelayPcm);
