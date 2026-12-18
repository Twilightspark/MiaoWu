#include "slides.h"

namespace mw::office::slides {
Parts themeParts()
{
    Parts parts;
    const QByteArray p="http://schemas.openxmlformats.org/presentationml/2006/main";
    const QByteArray a="http://schemas.openxmlformats.org/drawingml/2006/main";
    const QByteArray r="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    const QByteArray namespaces=" xmlns:p=\""+p+"\" xmlns:a=\""+a+"\" xmlns:r=\""+r+"\"";
    const QByteArray tree=R"(<p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr></p:spTree>)";
    const QByteArray mapping=R"(<p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/>)";
    parts["ppt/slideMasters/slideMaster1.xml"]="<p:sldMaster"+namespaces+"><p:cSld>"+tree+"</p:cSld>"+mapping+
        "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst>"
        "<p:txStyles><p:titleStyle/><p:bodyStyle/><p:otherStyle/></p:txStyles></p:sldMaster>";
    parts["ppt/slideLayouts/slideLayout1.xml"]="<p:sldLayout"+namespaces+
        " type=\"blank\" preserve=\"1\"><p:cSld name=\"Blank\">"+tree+
        "</p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>";
    const QByteArray relStart=R"(<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">)";
    parts["ppt/slideMasters/_rels/slideMaster1.xml.rels"]=relStart+
        "<Relationship Id=\"rId1\" Type=\""+r+"/slideLayout\" Target=\"../slideLayouts/slideLayout1.xml\"/>"
        "<Relationship Id=\"rId2\" Type=\""+r+"/theme\" Target=\"../theme/theme1.xml\"/></Relationships>";
    parts["ppt/slideLayouts/_rels/slideLayout1.xml.rels"]=relStart+
        "<Relationship Id=\"rId1\" Type=\""+r+"/slideMaster\" Target=\"../slideMasters/slideMaster1.xml\"/></Relationships>";

    const auto fill=QByteArray("<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>");
    QByteArray lines;
    for (int width : {9525,25400,38100})
        lines+="<a:ln w=\""+QByteArray::number(width)+"\">"+fill+"<a:prstDash val=\"solid\"/></a:ln>";
    const QByteArray font=R"(<a:latin typeface="Arial"/><a:ea typeface="Microsoft YaHei"/><a:cs typeface="Arial"/>)";
    parts["ppt/theme/theme1.xml"]="<a:theme xmlns:a=\""+a+"\" name=\"MiaoWu Office\">"
        "<a:themeElements><a:clrScheme name=\"Quarterly\">"
        "<a:dk1><a:srgbClr val=\"182F3D\"/></a:dk1><a:lt1><a:srgbClr val=\"FFFFFF\"/></a:lt1>"
        "<a:dk2><a:srgbClr val=\"304A5C\"/></a:dk2><a:lt2><a:srgbClr val=\"E8F0F3\"/></a:lt2>"
        "<a:accent1><a:srgbClr val=\"226675\"/></a:accent1><a:accent2><a:srgbClr val=\"006F85\"/></a:accent2>"
        "<a:accent3><a:srgbClr val=\"75929D\"/></a:accent3><a:accent4><a:srgbClr val=\"CB8042\"/></a:accent4>"
        "<a:accent5><a:srgbClr val=\"782E54\"/></a:accent5><a:accent6><a:srgbClr val=\"34518B\"/></a:accent6>"
        "<a:hlink><a:srgbClr val=\"006F85\"/></a:hlink><a:folHlink><a:srgbClr val=\"782E54\"/></a:folHlink>"
        "</a:clrScheme><a:fontScheme name=\"Quarterly\"><a:majorFont>"+font+
        "</a:majorFont><a:minorFont>"+font+"</a:minorFont></a:fontScheme>"
        "<a:fmtScheme name=\"Quarterly\"><a:fillStyleLst>"+fill+fill+fill+"</a:fillStyleLst>"
        "<a:lnStyleLst>"+lines+"</a:lnStyleLst>"
        "<a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst>"
        "<a:bgFillStyleLst>"+fill+fill+fill+"</a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>";
    return parts;
}
}
