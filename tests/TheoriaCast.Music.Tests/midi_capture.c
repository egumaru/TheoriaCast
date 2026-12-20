// Independent Linux receiver for --midi-probe. Run in an empty private directory.
// Build with cc midi_capture.c -o midi-capture -lasound
#include <alsa/asoundlib.h>
#include <stdio.h>
#include <time.h>

int main(void)
{
    snd_seq_t *seq;
    snd_midi_event_t *decoder;
    if (snd_seq_open(&seq, "default", SND_SEQ_OPEN_INPUT, 0) < 0 ||
        snd_seq_set_client_name(seq, "MIDI isolated sink") < 0 ||
        snd_midi_event_new(65537, &decoder) < 0) return 1;
    snd_midi_event_no_status(decoder, 1);
    int port = snd_seq_create_simple_port(seq, "capture",
        SND_SEQ_PORT_CAP_WRITE | SND_SEQ_PORT_CAP_SUBS_WRITE,
        SND_SEQ_PORT_TYPE_MIDI_GENERIC | SND_SEQ_PORT_TYPE_APPLICATION);
    if (port < 0) return 1;
    FILE *out = fopen("sink.bin", "wbx"), *ticks = fopen("ticks", "wx");
    if (!out || !ticks) return 1;
    printf("%d:%d\n", snd_seq_client_id(seq), port);
    fflush(stdout);
    for (int received = 0; received < 119; )
    {
        snd_seq_event_t *event;
        struct timespec ts;
        if (snd_seq_event_input(seq, &event) < 0 || clock_gettime(CLOCK_MONOTONIC, &ts) < 0) return 1;
        if (event->type == SND_SEQ_EVENT_PORT_SUBSCRIBED) continue;
        unsigned char data[65537];
        long n = snd_midi_event_decode(decoder, data, sizeof(data), event);
        if (n <= 0 || fwrite(data, 1, n, out) != (size_t)n ||
            fprintf(ticks, "%ld\n", ts.tv_sec * 1000000 + ts.tv_nsec / 1000) < 0 ||
            fflush(out) || fflush(ticks)) return 1;
        received++;
    }
    snd_midi_event_free(decoder);
    snd_seq_close(seq);
    return fclose(out) || fclose(ticks);
}
