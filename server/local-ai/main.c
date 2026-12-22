#include "llama.h"
#include <fcntl.h>
#include <io.h>
#include <stdio.h>
#include <string.h>
#include <windows.h>
#include "ggml-backend.h"

/* Private pipes: little-endian length + NUL-separated turns. Replies are
 * five profile integers, then length-prefixed pieces terminated by zero.
 * On failure the pipe closes and the process exit code carries the error. */
static char input[200001], prompt[410000];
static llama_token tokens[32768], cached[32768];
static int cached_n, window, threads, gpu_layers;
static struct llama_context *ctx;

static void model_log(enum ggml_log_level level, const char *text, void *unused)
{
    (void)level;
    (void)unused;
    const char *line = strstr(text, "offloaded ");
    int actual, total;
    if (line && sscanf(line, "offloaded %d/%d", &actual, &total) == 2 &&
        actual >= 0 && actual <= total) gpu_layers = actual;
    fputs(text, stderr);
}

static int configure(struct llama_model *model)
{
    MEMORYSTATUSEX mem = { .dwLength = sizeof(mem) };
    SYSTEM_INFO si;
    GetSystemInfo(&si);
    threads = min(8, max(1, (int)si.dwNumberOfProcessors / 2));
    GlobalMemoryStatusEx(&mem);
    uint64_t budget = min(mem.ullAvailPhys, mem.ullAvailPageFile) / 4;
    int heads = llama_model_n_head(model);
    uint64_t kv = 4ULL * llama_model_n_layer(model) * llama_model_n_head_kv(model)
                  * llama_model_n_embd(model) / max(1, heads);
    window = min(32768, llama_model_n_ctx_train(model));
    while (window > 4096 && (uint64_t)window * max(kv, 65536ULL) > budget) window /= 2;
    if (window < 1024) return 0;
    struct llama_context_params cp = llama_context_default_params();
    cp.n_threads = cp.n_threads_batch = threads;
    cp.n_batch = 512;
    for (; window >= 1024; window /= 2) {
        cp.n_ctx = window;
        ctx = llama_init_from_model(model, cp);
        if (ctx) return 1;
    }
    return 0;
}

static int generate(struct llama_model *model, struct llama_chat_message *chat, size_t count)
{
    const struct llama_vocab *vocab = llama_model_get_vocab(model);
    const char *tmpl = llama_model_chat_template(model, NULL);
    if (!tmpl) return 4;
    int n;
    for (;;) {
        int len = llama_chat_apply_template(tmpl, chat, count, true, prompt, sizeof(prompt));
        if (len <= 0 || len >= (int)sizeof(prompt)) return 4;
        char arch[64];
        if (llama_model_meta_val_str(model, "general.architecture", arch, sizeof(arch)) == 5
            && !strcmp(arch, "qwen3")) {
            const char suffix[] = "<think>\n\n</think>\n\n";
            if (len + sizeof(suffix) >= sizeof(prompt)) return 5;
            memcpy(prompt + len, suffix, sizeof(suffix));
            len += sizeof(suffix) - 1;
        }
        n = llama_tokenize(vocab, prompt, len, tokens, window, true, true);
        if (n > 0 && n <= window - window / 4) break;
        if (count <= 2) return 5;
        memmove(chat + 1, chat + 3, (count - 3) * sizeof(*chat));
        count -= 2;
    }
    const int limit = min(8192, window / 4);
    int reuse = 0;
    while (reuse < cached_n && reuse < n - 1 && cached[reuse] == tokens[reuse]) reuse++;
    if (!reuse || !llama_memory_seq_rm(llama_get_memory(ctx), 0, reuse, -1)) {
        llama_memory_clear(llama_get_memory(ctx), true);
        reuse = 0;
    }
    uint32_t profile[] = {window, limit, threads, reuse, gpu_layers};
    if (fwrite(profile, sizeof(profile), 1, stdout) != 1 || fflush(stdout)) return 6;
    memcpy(cached, tokens, n * sizeof(*tokens));
    cached_n = n;
    struct llama_sampler *sampler = llama_sampler_init_greedy();
    int result = 6;
    for (int i = reuse; i < n; i += 512) {
        int size = n - i > 512 ? 512 : n - i;
        if (llama_decode(ctx, llama_batch_get_one(tokens + i, size))) goto done;
    }
    for (int i = 0; i < limit; i++) {
        llama_token tok = llama_sampler_sample(sampler, ctx, -1);
        if (llama_vocab_is_eog(vocab, tok)) { result = 0; break; }
        char piece[8192];
        int len = llama_token_to_piece(vocab, tok, piece, sizeof(piece), 0, false);
        if (len < 0) break;
        if (len && (fwrite(&len, 4, 1, stdout) != 1 ||
                    fwrite(piece, 1, len, stdout) != (size_t)len || fflush(stdout))) break;
        if (i == limit - 1) { result = 7; break; }
        if (llama_decode(ctx, llama_batch_get_one(&tok, 1))) break;
        cached[cached_n++] = tok;
    }
done:
    llama_sampler_free(sampler);
    return result;
}

static int request(struct llama_model *model, uint32_t size)
{
    struct llama_chat_message chat[26] = {
        {"system", "You are an offline tutor. Answer in the user's language. Explain key steps and assumptions. If unsure, say so."}
    };
    size_t count = 1;
    if (!size || size >= sizeof(input) || fread(input, 1, size, stdin) != size || input[size - 1]) return 2;
    for (size_t i = 0; i < size; i += strlen(input + i) + 1) {
        if (count >= 26 || !input[i]) return 2;
        chat[count].role = count % 2 ? "user" : "assistant";
        chat[count++].content = input + i;
    }
    if (count % 2) return 2;
    return generate(model, chat, count);
}

int main(void)
{
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
    llama_log_set(model_log, NULL);
#ifdef FINEDU_CUDA_PLUGIN
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    if (!SetDllDirectoryW(L".\\cuda") || !ggml_backend_load(".\\cuda\\ggml-cuda.dll")) return 8;
#elif defined(FINEDU_VK_PLUGIN)
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    if (!ggml_backend_load(".\\ggml-vulkan.dll")) return 8;
#endif
    llama_backend_init();
    struct llama_model_params mp = llama_model_default_params();
    ggml_backend_dev_t gpu = ggml_backend_dev_by_type(GGML_BACKEND_DEVICE_TYPE_GPU);
    if (gpu) {
        size_t free_bytes, total;
        ggml_backend_dev_memory(gpu, &free_bytes, &total);
        WIN32_FILE_ATTRIBUTE_DATA file;
        if (GetFileAttributesExA("model.gguf", GetFileExInfoStandard, &file)) {
            uint64_t bytes = ((uint64_t)file.nFileSizeHigh << 32) | file.nFileSizeLow;
            if (free_bytes > bytes + (4ULL << 30)) gpu_layers = 999;
        }
    }
    mp.n_gpu_layers = gpu_layers;
#if defined(FINEDU_VK_PLUGIN) || defined(FINEDU_CUDA_PLUGIN)
    if (!gpu_layers) return 8;
#endif
    gpu_layers = 0;
    struct llama_model *model = llama_model_load_from_file("model.gguf", mp);
#if defined(FINEDU_VK_PLUGIN) || defined(FINEDU_CUDA_PLUGIN)
    if (model && !gpu_layers) return 8;
#endif
    int result = !model ? 3 : !configure(model) ? 6 : 0;
    uint32_t size;
    while (!result && fread(&size, sizeof(size), 1, stdin) == 1) {
        result = request(model, size);
        if (!result) {
            uint32_t end = 0;
            if (fwrite(&end, sizeof(end), 1, stdout) != 1 || fflush(stdout)) break;
        }
    }
    if (ctx) llama_free(ctx);
    if (model) llama_model_free(model);
    llama_backend_free();
    return result;
}
