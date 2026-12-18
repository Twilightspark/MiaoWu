#include "view.h"
int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()<4 || args.size()>5 || !scopeName(args[3]))
        return 2;
    const auto state=stateDirectory(args[1]), authority=stateDirectory(args[2]);
    if (state.isEmpty() || authority.isEmpty() || state.compare(authority,Qt::CaseInsensitive)==0)
        return 2;
    View view(state,authority,args[3]);
    if (args.size()==5 && args[4]=="--bound")
        return runPlugin(view,{{},{"knowledge","memory"},{},{}});
    if (args.size()!=4)
        return 2;
    view.show();
    return app.exec();
}
