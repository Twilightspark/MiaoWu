#include "sdk/plugin_host.h"
#include <QApplication>
#include <QCryptographicHash>
#include <QFile>
#include <QHeaderView>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QRegularExpression>
#include <QTableWidget>
#include <QVBoxLayout>
#include <cstdio>
#include <memory>
#ifdef Q_OS_WIN
#include <fcntl.h>
#include <io.h>
#endif

namespace {
using namespace mw::core;
using namespace mw::sdk;
const QString service="format.mwtable.preview@1";
const Error invalid{ErrorCode::Invalid,"Invalid MWTable input"};
const QRegularExpression identifier(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");
constexpr int maxBytes=65536,maxColumns=8,maxRows=20;

Result<QJsonObject> preview(const QByteArray &body)
{
    if (body.isEmpty() || body.size()>maxBytes)
        return invalid;
    auto text=QString::fromUtf8(body);
    if (text.toUtf8()!=body)
        return invalid;
    if (text.startsWith(QChar(0xFEFF)))
        text.remove(0,1);
    text.replace("\r\n","\n");
    for (const auto character : text)
        if ((character.unicode()<32 && character!='\t' && character!='\n') || character==QChar(0x7F))
            return invalid;
    auto lines=text.split('\n');
    if (!lines.isEmpty() && lines.last().isEmpty())
        lines.removeLast();
    if (lines.isEmpty() || lines.first().trimmed().isEmpty())
        return invalid;
    const auto headers=lines.takeFirst().split('\t');
    if (headers.size()>maxColumns)
        return invalid;
    QJsonArray rows;
    for (const auto &line : lines) {
        auto cells=line.split('\t');
        if (cells.size()>headers.size())
            return invalid;
        if (rows.size()>=maxRows)
            continue;
        while (cells.size()<headers.size())
            cells.append(QString{});
        rows.append(QJsonArray::fromStringList(cells));
    }
    return QJsonObject{{"headers",QJsonArray::fromStringList(headers)},{"rows",rows},
        {"totalRows",lines.size()},{"truncated",lines.size()>maxRows}};
}

QByteArray json(const QJsonObject &object) {return QJsonDocument(object).toJson(QJsonDocument::Compact);}

class Viewer final : public Plugin {
public:
    Viewer(QString scope,QString caller):scope_(std::move(scope)),caller_(std::move(caller)) {}

    Result<void> activate(Context &context) override
    {
        auto registered=context.provide(service,"preview",[this](InvokeContext &invoke,const JsonValue &request,Responder &reply){
            if (invoke.scope!=scope_ || invoke.caller!=caller_) {
                reply.error(ErrorCode::Denied,"MWTable is outside the selected file grant");
                return;
            }
            if (invoke.cancelled())
                return;
            const auto raw=request.toJson();
            const auto *bytes=std::get_if<QByteArray>(&raw);
            if (!bytes || bytes->size()>90000 || !request.object()) {
                reply.error(invalid.code,invalid.message);
                return;
            }
            const auto input=QJsonDocument::fromJson(*bytes).object();
            const auto encoded=input["base64"].toString().toLatin1();
            const auto body=QByteArray::fromBase64(encoded);
            const auto expected=input["sha256"].toString().toLatin1();
            if (input.size()!=2 || body.toBase64()!=encoded || body.size()>maxBytes ||
                QCryptographicHash::hash(body,QCryptographicHash::Sha256).toHex()!=expected) {
                reply.error(invalid.code,invalid.message);
                return;
            }
            const auto result=preview(body);
            if (const auto *error=std::get_if<Error>(&result)) {
                reply.error(error->code,error->message);
            } else {
                const auto response=JsonValue::parse(json(std::get<QJsonObject>(result)));
                if (const auto *value=std::get_if<JsonValue>(&response))
                    reply.result(*value);
                else
                    reply.error(ErrorCode::Unavailable,"MWTable preview unavailable");
            }
        });
        if (const auto *error=std::get_if<Error>(&registered))
            return *error;
        handler_=std::get<Handle>(std::move(registered));
        return std::monostate{};
    }
    void deactivate(StopReason) override {handler_.reset();}

private:
    QString scope_,caller_;
    std::optional<Handle> handler_;
};

int show(const QJsonObject &object,QApplication &app)
{
    QWidget window;
    auto *layout=new QVBoxLayout(&window);
    window.setWindowTitle(QString::fromUtf8(u8"MWTable 只读预览"));
    const auto headers=object["headers"].toArray(),rows=object["rows"].toArray();
    auto *table=new QTableWidget(rows.size(),headers.size(),&window);
    table->setEditTriggers(QAbstractItemView::NoEditTriggers);
    table->horizontalHeader()->setSectionResizeMode(QHeaderView::Stretch);
    for (int column=0;column<headers.size();++column)
        table->setHorizontalHeaderItem(column,new QTableWidgetItem(headers.at(column).toString()));
    for (int row=0;row<rows.size();++row) {
        const auto current=rows.at(row).toArray();
        for (int column=0;column<current.size();++column) {
            auto *item=new QTableWidgetItem(current.at(column).toString());
            item->setFlags(item->flags() & ~Qt::ItemIsEditable);
            table->setItem(row,column,item);
        }
    }
    layout->addWidget(table);
    if (object["truncated"].toBool())
        layout->addWidget(new QLabel(QString::fromUtf8(u8"显示前 %1 行，共 %2 行。").arg(rows.size()).arg(object["totalRows"].toInt())));
    window.resize(660,410);
    window.show();
    return app.exec();
}
}

int main(int argc,char **argv)
{
    const auto graphical=argc==2 && QByteArray(argv[1])=="--view-stdin";
    std::unique_ptr<QCoreApplication> app;
    if (graphical)
        app=std::make_unique<QApplication>(argc,argv);
    else
        app=std::make_unique<QCoreApplication>(argc,argv);
    const auto args=app->arguments();
    if (args.size()==3 && args[1].startsWith("--caller=") && args[2].startsWith("--workspace=")) {
        const auto caller=args[1].mid(9),scope=args[2].mid(12);
        if (!identifier.match(caller).hasMatch() || !identifier.match(scope).hasMatch())
            return 2;
        Viewer viewer(scope,caller);
        return runPlugin(viewer,{{service},{},{},{}});
    }
    if (args.size()!=2 || (args[1]!="--inspect-stdin" && !graphical))
        return 2;
#ifdef Q_OS_WIN
    if (_setmode(_fileno(stdin),_O_BINARY)==-1)
        return 2;
#endif
    QByteArray body(maxBytes+1,0);
    const auto size=std::fread(body.data(),1,static_cast<size_t>(body.size()),stdin);
    if (std::ferror(stdin))
        return 2;
    body.resize(static_cast<int>(size));
    const auto result=preview(body);
    const auto *table=std::get_if<QJsonObject>(&result);
    if (!table) {
        std::fputs("Invalid MWTable data\n",stderr);
        return 3;
    }
    if (graphical)
        return show(*table,static_cast<QApplication &>(*app));
    const auto output=json(*table);
    return std::fwrite(output.constData(),1,static_cast<size_t>(output.size()),stdout)==static_cast<size_t>(output.size()) ? 0 : 1;
}
