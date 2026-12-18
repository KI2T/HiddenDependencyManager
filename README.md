# HiddenDependencyManager
A little more invasive dependency manager for Java projects. Analyzes build.gradle/pom.xml file and shows all used libs. 
Useful for changing versions manually to fight CVEs and keep the compatibility with other components.

With "Analyze hidden dependencies" checkbox enabled it runs a **gradle dependency insight ** therefore the project has to be buildable!
With "Analyze hidden dependencies" checkbox **DISabled ** it simply analyzes the build.gradle file alone. No need to have a project buildable (or even existing lol)

"Select version" dropdown allows changing an implementation version used. That dropdown only shows existing and compatible versions. *BOM hints towards what version will be used if no version is specified directly.

Changing a version adds a line in "Pending changes" section for easy copypasting.

"Update automatically" button changes the build/pom file. USE IT AT YOUR OWN RISK (better not use it at all)

"Spring boot version" dropdown at the top allows changing Spring boot version. That allows tracking which spring components are compatible or not (not compatible will be highlighted in red)
Its purpose is to manage components which version numbers dont match the spring boot version number directly (for example spring-beans or spring-expression) so you dont have to look it up in the version compatibility table yourself.

Allows running a CVE report. Requires trivy installed with scan2html plugin

Online retrieval data is cached but it's not a bulletproof mechanism and yet to be tweaked.

The tool has not been tested properly so do it at your own risk.

