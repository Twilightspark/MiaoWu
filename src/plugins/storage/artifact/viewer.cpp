#include "viewer.h"
int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    if (app.arguments().size()!=3)
        return 2;
    Viewer viewer(app.arguments()[1],app.arguments()[2]);
    viewer.show();
    return app.exec();
}
