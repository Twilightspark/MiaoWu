#include "snapshot_file.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDeadlineTimer>
#include <QMap>
#include <QRegularExpression>
#include <QTimer>
#include <cstdio>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::snapshot;

const QString service = QStringLiteral("tool.snapshot@1");
constexpr int idleMs = 15000;
const QRegularExpression identity(QStringLiteral(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)"));
const QRegularExpression businessId(QStringLiteral(R"(\A[A-Za-z][A-Za-z0-9_-]{0,63}\z)"));
const QRegularExpression sha256(QStringLiteral(R"(\A[0-9a-f]{64}\z)"));

struct Options {
    QString workspace, manager, resource, digest, file;
};

std::optional<Options> parseOptions(const QStringList &args)
{
    QMap<QString, QString> values;
    const QSet<QString> names{"workspace","manager","resource","digest","file"};
    for (const auto &arg : args.mid(1)) {
        const auto equals = arg.indexOf('=');
        if (!arg.startsWith("--") || equals < 3)
            return {};
        const auto name = arg.mid(2, equals - 2);
        if (!names.contains(name) || values.contains(name))
            return {};
        values.insert(name, arg.mid(equals + 1));
    }
    Options options{values.value("workspace"), values.value("manager"), values.value("resource"),
                    values.value("digest"), values.value("file")};
    if (!identity.match(options.workspace).hasMatch() || !identity.match(options.manager).hasMatch() ||
        !businessId.match(options.resource).hasMatch() || !sha256.match(options.digest).hasMatch() ||
        !validPath(options.file))
        return {};
    return options;
}

const QString *field(const JsonValue::Object &object, const QString &name)
{
    const auto it = object.find(name);
    return it == object.end() ? nullptr : it->second.string();
}

class Snapshot final : public Plugin {
public:
    explicit Snapshot(Options options) : options_(std::move(options))
    {
        idle_.setSingleShot(true);
        idle_.setTimerType(Qt::PreciseTimer);
        QObject::connect(&idle_, &QTimer::timeout, QCoreApplication::instance(), &QCoreApplication::quit);
    }

    Result<void> activate(Context &context) override
    {
        auto registered = context.provide(service, "read",
            [this](InvokeContext &invoke, const JsonValue &params, Responder &reply) {
                idle_.stop();
                const auto response = read(invoke, params);
                if (const auto *error = std::get_if<Error>(&response))
                    reply.error(error->code, error->message);
                else
                    reply.result(std::get<JsonValue>(response));
                idle_.start(idleMs);
            });
        if (const auto *error = std::get_if<Error>(&registered))
            return *error;
        handle_ = std::get<Handle>(std::move(registered));
        idle_.start(idleMs);
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        idle_.stop();
        handle_.reset();
    }

private:
    Result<JsonValue> read(const InvokeContext &invoke, const JsonValue &params) const
    {
        if (invoke.caller != options_.manager || invoke.scope != options_.workspace)
            return Error{ErrorCode::Denied, "Snapshot caller or workspace does not match"};
        const auto *object = params.object();
        if (!object || object->size() != 3)
            return invalid();
        const auto *operation = field(*object, "operationId"), *resource = field(*object, "resourceId"),
                   *digest = field(*object, "sha256");
        if (!operation || !businessId.match(*operation).hasMatch() || !resource ||
            !businessId.match(*resource).hasMatch() || !digest || !sha256.match(*digest).hasMatch())
            return invalid();
        if (*resource != options_.resource)
            return Error{ErrorCode::Denied, "Snapshot resource does not match"};
        if (*digest != options_.digest)
            return conflict();
        if (invoke.cancelled())
            return Error{ErrorCode::Cancelled, "Snapshot call cancelled"};
        const QDeadlineTimer deadline(invoke.timeoutMs, Qt::PreciseTimer);
        auto loaded = readFile(options_.file);
        if (const auto *error = std::get_if<Error>(&loaded))
            return *error;
        auto bytes = std::get<QByteArray>(std::move(loaded));
        const auto size = bytes.size();
        if (size > byteLimit)
            return invalid();
        if (QCryptographicHash::hash(bytes, QCryptographicHash::Sha256).toHex() != digest->toLatin1())
            return conflict();
        if (bytes.startsWith("\xef\xbb\xbf"))
            bytes.remove(0, 3);
        // Prefix one ordinary character so Qt preserves any second U+FEFF in the text.
        bytes.prepend('x');
        const auto decoded = QString::fromUtf8(bytes.constData(), bytes.size());
        if (decoded.contains(QChar(0)) || decoded.toUtf8() != bytes)
            return invalid();
        if (invoke.cancelled())
            return Error{ErrorCode::Cancelled, "Snapshot call cancelled"};
        if (deadline.hasExpired())
            return Error{ErrorCode::Timeout, "Snapshot read deadline exceeded"};
        return JsonValue(JsonValue::Object{{"operationId", JsonValue(*operation)}, {"resourceId", JsonValue(*resource)},
            {"sha256", JsonValue(*digest)}, {"bytes", JsonValue::fromInteger(size)}, {"text", JsonValue(decoded.mid(1))}});
    }

    static Error invalid() { return {ErrorCode::Invalid, "Invalid snapshot parameters or UTF-8 content"}; }
    static Error conflict() { return {ErrorCode::Conflict, "Snapshot digest does not match"}; }

    const Options options_;
    QTimer idle_;
    Handle handle_;
};
}

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    auto options = parseOptions(app.arguments());
    if (!options) {
        std::fputs("Snapshot startup: INVALID options\n", stderr);
        return 2;
    }
    Snapshot snapshot(std::move(*options));
    return runPlugin(snapshot, {{service}, {}, {}, {}});
}
