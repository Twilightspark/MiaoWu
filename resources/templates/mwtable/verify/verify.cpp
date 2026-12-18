#include <QCoreApplication>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QProcess>
#include <cstdio>

namespace {
struct Outcome {
    int code;
    QByteArray output;
};

Outcome inspect(const QString &program,const QByteArray &input)
{
    QProcess process;
    process.start(program,{"--inspect-stdin"});
    if (!process.waitForStarted(3000))
        return {-1,{}};
    process.write(input);
    process.closeWriteChannel();
    if (!process.waitForFinished(5000) || process.exitStatus()!=QProcess::NormalExit)
        return {-1,{}};
    return {process.exitCode(),process.readAllStandardOutput()};
}
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()!=3)
        return 2;
    QFile fixture(args[2]);
    if (!fixture.open(QIODevice::ReadOnly))
        return 2;
    const auto accepted=inspect(args[1],fixture.readAll());
    const auto object=QJsonDocument::fromJson(accepted.output).object();
    const auto headers=object["headers"].toArray(),rows=object["rows"].toArray();
    if (accepted.code || headers.size()!=3 || headers.at(0)!=QString::fromUtf8(u8"日期") ||
        rows.size()!=20 || object["totalRows"]!=25 || object["truncated"]!=true ||
        rows.at(2).toArray().at(1)!=QString{} || rows.at(3).toArray().at(2)!="=SUM(B2:B4)")
        return 3;
    for (const auto &bad : {QByteArray("\xff\tb"), QByteArray("a\tb\n1\t2\t3"), QByteArray(65537,'A'),
                            QByteArray("a\tb\tc\td\te\tf\tg\th\ti\n1\n"), QByteArray("a\tb\rx\ty")}) {
        const auto refused=inspect(args[1],bad);
        if (refused.code!=3 || !refused.output.isEmpty())
            return 4;
    }
    std::puts("Verified UTF-8, 20 preview rows, literal formula, empty cell and five rejected input vectors");
    return 0;
}
