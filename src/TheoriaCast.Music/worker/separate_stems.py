"""Run an approved local Demucs checkpoint and write aligned float WAV stems."""
import argparse
import hashlib
import io
import json
from importlib.metadata import version
from pathlib import Path

RELEASE = "4.0.1"
SHA256 = "8726e21a993978c7ba086d3872e7608d7d5bfca646ca4aca459ffda844faa8b4"
SOURCES = ("drums", "bass", "other", "vocals")


def main():
    parser = argparse.ArgumentParser(__doc__)
    parser.add_argument("weights", type=Path)
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--device", choices=("cpu", "cuda"), default="cpu")
    args = parser.parse_args()

    weights = args.weights.read_bytes()
    if hashlib.sha256(weights).hexdigest() != SHA256 or version("demucs") != RELEASE:
        raise ValueError("The approved Demucs checkpoint or runtime does not match")

    import soundfile
    import torch
    from demucs.apply import apply_model
    from demucs.audio import convert_audio
    from demucs.states import load_model

    torch.set_num_threads(4)
    # The loaded bytes are the exact checkpoint verified above.
    package = torch.load(io.BytesIO(weights), map_location="cpu", weights_only=False)
    model = load_model(package).eval()
    if tuple(model.sources) != SOURCES:
        raise ValueError("The approved Demucs model must supply all four stems")
    signal, rate = soundfile.read(args.source, dtype="float32", always_2d=True)
    wave = convert_audio(torch.from_numpy(signal.T.copy()), rate, model.samplerate, model.audio_channels)
    reference = wave.mean(dim=0)
    mean = reference.mean()
    deviation = reference.std(unbiased=False).clamp_min(1e-8)
    with torch.inference_mode():
        output = apply_model(model, ((wave - mean) / deviation).unsqueeze(0), device=args.device,
                             shifts=0, progress=False, split=True, overlap=.25, segment=7.5)[0].cpu()
        output = output * deviation + mean / len(SOURCES)
    if output.shape[-1] != wave.shape[-1] or not torch.isfinite(output).all():
        raise ValueError("Demucs returned invalid or misaligned audio")
    for source, samples in zip(SOURCES, output):
        soundfile.write(args.output / (source + ".wav"), samples.T.contiguous().numpy(),
                        model.samplerate, subtype="FLOAT")

    print(json.dumps({"demucs": RELEASE, "torch": str(torch.__version__), "torchaudio": version("torchaudio"),
                      "soundfile": soundfile.__version__, "shift_count": 0,
                      "overlap": .25, "segment_seconds": 7.5, "sample_rate": model.samplerate}))


if __name__ == "__main__":
    main()
