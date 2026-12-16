#include "plugins/ui/approval/approval.h"
#include "plugins/model/stream_contract.h"
#include <QApplication>

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    app.setQuitOnLastWindowClosed(false);
    const auto args = app.arguments();
    if (args.size() != 2 || !args.at(1).startsWith("--workspace=") ||
        !mw::model::id(args.at(1).mid(12)))
        return 2;
    const auto platform = QApplication::platformName();
    mw::approval::Approval approval(args.at(1).mid(12),platform == "windows" || platform == "xcb");
    return mw::sdk::runPlugin(approval,{{"approval.ask@1"},{},{},{}});
}
