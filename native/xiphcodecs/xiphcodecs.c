/*
 * xiphcodecs.dll の中継。libvorbisfile の OggVorbis_File は呼び出し側が確保する構造体なので、
 * 大きさを C# の側で決め打ちしなくて済むよう、確保と解放だけをここで行う。
 * ほかの関数（ov_*、op_*）は、ライブラリのものを xiphcodecs.def でそのまま公開する。
 */
#include <stdlib.h>
#include <vorbis/vorbisfile.h>

/* 開けなかった場合は NULL を返し、理由（ov_open_callbacks の戻り値）を error に入れる。 */
OggVorbis_File *xc_ov_open(void *datasource, ov_callbacks callbacks, int *error)
{
    OggVorbis_File *vf = calloc(1, sizeof(OggVorbis_File));
    if (vf == NULL)
    {
        *error = OV_EFAULT;
        return NULL;
    }

    int result = ov_open_callbacks(datasource, vf, NULL, 0, callbacks);
    if (result != 0)
    {
        free(vf);
        *error = result;
        return NULL;
    }
    *error = 0;
    return vf;
}

void xc_ov_close(OggVorbis_File *vf)
{
    if (vf != NULL)
    {
        ov_clear(vf);
        free(vf);
    }
}
