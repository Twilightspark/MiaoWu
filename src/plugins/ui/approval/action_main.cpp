#include "action_approval.h"
#include "contracts/action.h"
#include <QApplication>

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    app.setQuitOnLastWindowClosed(false);
    using namespace mw::action;
    const bool sharing = app.arguments().size() == 4;
    QSet<QString> keys{"workspace","manager"};
    if (sharing)
        keys.insert("share");
    const auto args = options(app.arguments(),keys);
    if (!args || !id(args->value("workspace")) || !id(args->value("manager")) ||
        (sharing && args->value("share") != "on"))
        return 2;
    const auto platform = app.platformName();
    mw::approval::ActionApproval approval(args->value("workspace"),args->value("manager"),
                                         platform == "windows" || platform == "xcb",sharing);
    return mw::sdk::runPlugin(approval,{{approvalService},{},{},{}});
}
