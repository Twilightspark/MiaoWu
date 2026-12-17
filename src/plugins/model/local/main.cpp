#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"

#include <llama.h>

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDeadlineTimer>
#include <QElapsedTimer>
#include <QFile>
#include <QFileInfo>
#include <QTextCodec>
#include <QTimer>
#include <QThread>

#include <atomic>
#include <cstdio>
#include <memory>
#include <mutex>
#include <thread>
#include <vector>
#if defined(__GNUC__) && (defined(__x86_64__) || defined(__i386__))
#include <cpuid.h>
#elif defined(_MSC_VER)
#include <intrin.h>
#endif

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::model;

constexpr int contextSize = 2048;
constexpr int maxGenerated = 96;
constexpr char approvedSha[] = "74a4da8c9fdbcd15bd1f6d01d621410d31c6fc00986f5eb687824e7b93d7a9db";

JsonValue message(const QString &role,const QString &text)
{
    return JsonValue(JsonValue::Object{{"role",JsonValue(role)},{"text",JsonValue(text)}});
}

struct Abort {
    std::atomic<bool> cancelled{false};
    const QDeadlineTimer deadline;
    explicit Abort(int ms) : deadline(ms) {}
    bool stopped() const { return cancelled.load() || deadline.hasExpired(); }
    Error error() const
    {
        return {cancelled ? ErrorCode::Cancelled : ErrorCode::Timeout,QStringLiteral("Local inference stopped")};
    }
};

using Fragment = std::function<void(const QString &)>;

bool supportsBackend()
{
#if defined(__GNUC__) && (defined(__x86_64__) || defined(__i386__))
    unsigned eax,ebx,ecx,edx;
    return __get_cpuid(1,&eax,&ebx,&ecx,&edx) && (ecx & bit_SSE4_2);
#elif defined(_MSC_VER) && defined(_M_X64)
    int registers[4]{};
    __cpuid(registers,1);
    return (registers[2] & (1 << 20)) != 0;
#else
    return false;
#endif
}

class Engine {
public:
    explicit Engine(QString weights) : weights_(std::move(weights)), supported_(supportsBackend())
    {
        if (supported_)
            llama_backend_init();
    }
    ~Engine()
    {
        cache_.reset();
        model_.reset();
        if (supported_)
            llama_backend_free();
    }

    void invalidate()
    {
        cache_.reset();
        previous_.clear();
    }

    Result<void> infer(const JsonValue::Array &messages,Abort &abort,const Fragment &fragment)
    {
        if (!supported_)
            return Error{ErrorCode::Unsupported,"Local CPU backend requires SSE4.2"};
        QElapsedTimer elapsed;
        elapsed.start();
        if (!model_) {
            auto loaded = load(abort);
            if (const auto *error = std::get_if<Error>(&loaded))
                return *error;
            std::fprintf(stderr,"local-model: load_ms=%lld\n",static_cast<long long>(elapsed.elapsed()));
        }
        const auto templ = llama_model_chat_template(model_.get());
        if (!templ)
            return Error{ErrorCode::Unsupported,"Model chat template missing"};
        std::vector<std::pair<QByteArray,QByteArray>> encoded;
        std::vector<llama_chat_message> chat;
        encoded.reserve(messages.size());
        chat.reserve(messages.size());
        for (const auto &entry : messages) {
            const auto *role = string(entry,"role");
            const auto *text = string(entry,"text");
            if (!exact(entry,2) || !role || (*role != "user" && *role != "assistant") || !text ||
                text->contains(QChar::Null) || text->contains("<|im_start|>") ||
                text->contains("<|im_end|>") || text->contains("<|endoftext|>"))
                return Error{ErrorCode::Invalid,"Invalid local model message"};
            encoded.emplace_back(role->toUtf8(),text->toUtf8());
        }
        for (const auto &entry : encoded)
            chat.push_back({entry.first.constData(),entry.second.constData()});
        const auto *vocab = llama_model_get_vocab(model_.get());
        std::vector<llama_token> tokens(contextSize-maxGenerated);
        int count=0;
        for (;;) {
            const auto length=llama_chat_apply_template(templ,chat.data(),chat.size(),true,nullptr,0);
            if (length<=0 || length>int(bodyLimit)*2)
                return Error{ErrorCode::Unsupported,"Cannot format model chat template"};
            QByteArray prompt(length+1,'\0');
            if (llama_chat_apply_template(templ,chat.data(),chat.size(),true,prompt.data(),prompt.size())!=length)
                return Error{ErrorCode::Internal,"Cannot format model prompt"};
            count=llama_tokenize(vocab,prompt.constData(),length,tokens.data(),tokens.size(),true,true);
            if (count>0)
                break;
            // Remove only whole historical exchanges. Keep the summary and the current input.
            auto pair=chat.begin();
            while (pair+1<chat.end() && !(QByteArray(pair->role)=="user" &&
                                           QByteArray((pair+1)->role)=="assistant"))
                ++pair;
            if (pair+1>=chat.end()-1 || abort.stopped())
                return abort.stopped() ? abort.error() : Error{ErrorCode::Invalid,"Local model window exceeded"};
            chat.erase(pair,pair+2);
        }
        tokens.resize(count);
        if (abort.stopped())
            return abort.error();

        auto params = llama_context_default_params();
        params.n_ctx = contextSize;
        params.n_batch = 128;
        params.n_ubatch = 128;
        params.n_threads = qBound(1,QThread::idealThreadCount(),4);
        params.n_threads_batch = params.n_threads;
        auto context=std::move(cache_);
        int prefix=0;
        if (context) {
            while (prefix<count && prefix<int(previous_.size()) && tokens[prefix]==previous_[prefix])
                ++prefix;
        } else {
            context.reset(llama_init_from_model(model_.get(),params));
        }
        if (!context)
            return Error{ErrorCode::Unavailable,"Cannot allocate local model context"};
        int reused=qMin(prefix,count-1);
        if (!reused || !llama_kv_cache_seq_rm(context.get(),-1,reused,-1)) {
            llama_kv_cache_clear(context.get());
            reused=0;
        }
        std::fprintf(stderr,"local-model: prefix_tokens=%d reused_tokens=%d dropped_pairs=%zu\n",
                     prefix,reused,(messages.size()-chat.size())/2);
        llama_set_abort_callback(context.get(),[](void *state) {
            return static_cast<Abort *>(state)->stopped();
        },&abort);
        for (int offset=reused; offset<count; offset+=int(params.n_batch)) {
            const auto length = qMin(count-offset,int(params.n_batch));
            if (llama_decode(context.get(),llama_batch_get_one(tokens.data()+offset,length)) != 0)
                return abort.stopped() ? abort.error() : Error{ErrorCode::Internal,"Local prompt evaluation failed"};
        }
        const std::unique_ptr<llama_sampler,decltype(&llama_sampler_free)> sampler(
            llama_sampler_init_greedy(),llama_sampler_free);
        if (!sampler)
            return Error{ErrorCode::Unavailable,"Cannot allocate local sampler"};
        QTextCodec::ConverterState utf8(QTextCodec::IgnoreHeader);
        auto *codec = QTextCodec::codecForName("UTF-8");
        bool output = false;
        qint64 firstMs = 0;
        for (int i=0; i<maxGenerated; ++i) {
            if (abort.stopped())
                return abort.error();
            auto token = llama_sampler_sample(sampler.get(),context.get(),-1);
            if (llama_vocab_is_eog(vocab,token)) {
                if (!output || utf8.remainingChars)
                    return Error{ErrorCode::Protocol,"Local model returned incomplete text"};
                std::fprintf(stderr,"local-model: prompt_tokens=%d output_tokens=%d first_ms=%lld total_ms=%lld\n",
                             count,i,static_cast<long long>(firstMs),static_cast<long long>(elapsed.elapsed()));
                llama_set_abort_callback(context.get(),nullptr,nullptr);
                previous_=std::move(tokens);
                cache_=std::move(context);
                return std::monostate{};
            }
            QByteArray piece(256,'\0');
            auto bytes = llama_token_to_piece(vocab,token,piece.data(),piece.size(),0,false);
            if (bytes < 0 && bytes >= -4096) {
                piece.resize(-bytes);
                bytes = llama_token_to_piece(vocab,token,piece.data(),piece.size(),0,false);
            }
            if (bytes < 0)
                return Error{ErrorCode::Protocol,"Local token piece too large"};
            const auto text = codec->toUnicode(piece.constData(),bytes,&utf8);
            if (utf8.invalidChars)
                return Error{ErrorCode::Protocol,"Local model returned invalid UTF-8"};
            if (!text.isEmpty()) {
                if (!output)
                    firstMs = elapsed.elapsed();
                output = true;
                fragment(text);
            }
            if (llama_decode(context.get(),llama_batch_get_one(&token,1)) != 0)
                return abort.stopped() ? abort.error() : Error{ErrorCode::Internal,"Local token evaluation failed"};
        }
        return Error{ErrorCode::Protocol,"Local model reached its output limit before finishing"};
    }

private:
    Result<void> load(Abort &abort)
    {
        const QFileInfo info(weights_);
        QFile file(weights_);
        if (!info.isAbsolute() || info.isSymLink() || !info.isFile() || !file.open(QIODevice::ReadOnly))
            return Error{ErrorCode::NotFound,"Local model weights missing"};
        QCryptographicHash hash(QCryptographicHash::Sha256);
        while (!file.atEnd()) {
            if (abort.stopped())
                return abort.error();
            const auto block = file.read(1024*1024);
            if (block.isEmpty())
                return Error{ErrorCode::Unavailable,"Cannot read local model weights"};
            hash.addData(block);
        }
        if (hash.result().toHex() != approvedSha)
            return Error{ErrorCode::Denied,"Local model weights do not match the approved SHA-256"};

        auto params = llama_model_default_params();
        params.n_gpu_layers = 0;
#ifdef Q_OS_WIN
        // Eager file I/O works on Win7, where PrefetchVirtualMemory is absent.
        params.use_mmap = false;
#endif
        params.progress_callback = [](float,void *state) {
            return !static_cast<Abort *>(state)->stopped();
        };
        params.progress_callback_user_data = &abort;
        model_.reset(llama_model_load_from_file(QFile::encodeName(weights_).constData(),params));
        if (!model_)
            return abort.stopped() ? abort.error() : Error{ErrorCode::Unavailable,"Cannot load local model on this host"};
        return std::monostate{};
    }

    QString weights_;
    const bool supported_;
    std::unique_ptr<llama_model,decltype(&llama_model_free)> model_{nullptr,llama_model_free};
    std::unique_ptr<llama_context,decltype(&llama_free)> cache_{nullptr,llama_free};
    std::vector<llama_token> previous_;
};

class Provider final : public Plugin {
    struct Job {
        InvokeContext invoke;
        Responder reply;
        Abort abort;
        std::mutex mutex;
        QStringList chunks;
        std::optional<Result<void>> result;

        Job(const InvokeContext &ctx,const Responder &response)
            : invoke(ctx), reply(response), abort(ctx.timeoutMs) {}
    };

public:
    explicit Provider(const QString &path) : engine_(path)
    {
        timer_.setInterval(20);
        QObject::connect(&timer_,&QTimer::timeout,&timer_,[this] { deliver(); });
    }
    ~Provider() override { stop(); }

    Result<void> activate(Context &context) override
    {
        auto registered = context.provide("model.chat@1","generate",
            [this](InvokeContext &invoke,const JsonValue &args,Responder &reply) { start(invoke,args,reply); },true);
        if (const auto *error = std::get_if<Error>(&registered))
            return *error;
        method_ = std::get<Handle>(std::move(registered));
        auto disconnected = context.onDisconnect([this] {
            if (job_)
                job_->abort.cancelled = true;
        });
        if (const auto *error = std::get_if<Error>(&disconnected))
            return *error;
        disconnect_ = std::get<Handle>(std::move(disconnected));
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        stop();
        engine_.invalidate();
        method_.reset();
        disconnect_.reset();
    }

private:
    void start(const InvokeContext &invoke,const JsonValue &args,Responder &reply)
    {
        if (job_) {
            reply.error(ErrorCode::Busy,"Local model is handling another request");
            return;
        }
        const auto *messages = field(args,"messages");
        const auto *turn = string(args,"turnId");
        const auto encoded = args.toJson();
        const auto *bytes = std::get_if<QByteArray>(&encoded);
        if (!exact(args,2) || !turn || !id(*turn) || turn->size() > 80 || !bytes ||
            bytes->size() > bodyLimit || !messages || !messages->array() || messages->array()->empty()) {
            reply.error(ErrorCode::Invalid,"Invalid local model request");
            return;
        }
        if (scope_!=invoke.scope || caller_!=invoke.caller) {
            engine_.invalidate();
            scope_=invoke.scope;
            caller_=invoke.caller;
        }
        job_ = std::make_shared<Job>(invoke,reply);
        try {
            worker_ = std::thread([this,job = job_,input = *messages->array()] {
                Result<void> result = Error{ErrorCode::Internal,"Local inference failed"};
                try {
                    result = engine_.infer(input,job->abort,[&](const QString &chunk) {
                        std::lock_guard<std::mutex> lock(job->mutex);
                        job->chunks.append(chunk);
                    });
                } catch (const std::bad_alloc &) {
                    result = Error{ErrorCode::Unavailable,"Insufficient memory for local inference"};
                } catch (...) {
                    // Keep the plugin control channel usable after a backend exception.
                }
                std::lock_guard<std::mutex> lock(job->mutex);
                job->result = std::move(result);
            });
        } catch (...) {
            job_.reset();
            reply.error(ErrorCode::Unavailable,"Cannot start local inference worker");
            return;
        }
        timer_.start();
    }

    void deliver()
    {
        auto &job = *job_;
        if (job.invoke.cancelled())
            job.abort.cancelled = true;
        QStringList chunks;
        std::optional<Result<void>> result;
        {
            std::lock_guard<std::mutex> lock(job.mutex);
            chunks.swap(job.chunks);
            result = job.result;
        }
        if (!job.invoke.cancelled() && !job.abort.cancelled)
            for (const auto &chunk : chunks)
                if (!job.reply.chunk(JsonValue(JsonValue::Object{{"text",JsonValue(chunk)}}))) {
                    job.abort.cancelled = true;
                    break;
                }
        if (!result)
            return;
        if (!job.invoke.cancelled() && !job.abort.cancelled) {
            if (const auto *error = std::get_if<Error>(&*result))
                job.reply.error(error->code,error->message);
            else
                job.reply.result(JsonValue(JsonValue::Object{{"finish",JsonValue(QStringLiteral("stop"))}}));
        }
        stop();
    }

    void stop()
    {
        timer_.stop();
        if (job_)
            job_->abort.cancelled = true;
        if (worker_.joinable())
            worker_.join();
        job_.reset();
    }

    Engine engine_;
    QString scope_,caller_;
    QTimer timer_;
    std::optional<Handle> method_, disconnect_;
    std::shared_ptr<Job> job_;
    std::thread worker_;
};

int probe(const QString &weights,bool longWindow)
{
    Engine model(weights);
    JsonValue::Array history{
        message("user",QString::fromUtf8(u8"请记住我的猫叫小橘。请回复这只猫的名字。"))
    };
    const auto generate = [&] {
        Abort abort(110000);
        QString answer;
        const auto result = model.infer(history,abort,[&](const QString &piece) { answer += piece; });
        if (const auto *error = std::get_if<Error>(&result)) {
            std::fprintf(stderr,"%s: %s\n",errorCodeName(error->code),qPrintable(error->message));
            return false;
        }
        history.push_back(message("assistant",answer));
        std::puts(answer.toUtf8().constData());
        return true;
    };
    if (!generate())
        return 1;
    if (longWindow) {
        for (int i=0;i<2;++i) {
            history.insert(history.begin(),message("assistant","OK"));
            history.insert(history.begin(),message("user",QStringLiteral(" 1234").repeated(2100)));
        }
        model.invalidate();
    }
    history.push_back(message("user",QString::fromUtf8(u8"刚才我说猫叫什么？只回复名字。")));
    if (!generate())
        return 1;
    const auto *answer = string(history.back(),"text");
    return answer && answer->contains(QString::fromUtf8(u8"小橘")) ? 0 : 1;
}
} // namespace

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args = app.arguments().mid(1);
    const bool diagnostics = args.size() == 2 && (args.first()=="--probe" || args.first()=="--probe-window");
    llama_log_set([](ggml_log_level level,const char *text,void *verbose) {
        if (verbose && level >= GGML_LOG_LEVEL_WARN)
            std::fputs(text,stderr);
    },diagnostics ? &app : nullptr);
    if (diagnostics)
        return probe(QFileInfo(args.last()).absoluteFilePath(),args.first()=="--probe-window");
    if (args.size() != 1 || !args.first().startsWith("--weights=") ||
        !QFileInfo(args.first().mid(10)).isAbsolute())
        return 2;
    Provider provider(args.first().mid(10));
    return runPlugin(provider,{{"model.chat@1"},{},{},{}});
}
